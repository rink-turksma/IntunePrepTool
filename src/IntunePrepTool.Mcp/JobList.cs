using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace IntunePrepTool.Mcp;

/// <summary>
/// Builds and Sandbox tests take longer than clients wait for an answer. A call returns after a short wait with the
/// result, or with a job number to ask for later. One job at a time: they write to the same package folder.
/// </summary>
internal sealed class JobList(TimeSpan wait) : IAsyncDisposable
{
    internal sealed class Job(int id, string kind)
    {
        private readonly Stopwatch _watch = Stopwatch.StartNew();
        public int Id => id;
        public string Kind => kind;
        public CancellationTokenSource Stop { get; } = new();
        public Task<JsonObject> Work { get; set; } = null!;

        /// <summary>What happens now, in our own words: never output of a script.</summary>
        public string Stage { get => Part is null ? _stage : $"{Part}: {_stage}"; set => _stage = value; }
        private string _stage = "starting";

        /// <summary>Which part of a larger job is running.</summary>
        public string? Part { get; set; }

        /// <summary>What the client should do while the job runs.</summary>
        public string Next { get; private set; } = Poll;
        private const string Poll = "Call ipt_status with this job number.";
        private TaskCompletionSource _turn = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Ends when the user has to do something: the client must hear that at once.</summary>
        public Task UserTurn => Volatile.Read(ref _turn).Task;

        public void Working(string stage) => (Stage, Next) = (stage, Poll);

        public void AskUser(string stage, string next)
        {
            (Stage, Next) = (stage, next);
            Interlocked.Exchange(ref _turn, new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
        }

        public int Seconds => (int)_watch.Elapsed.TotalSeconds;
        public void End() => _watch.Stop();
    }

    private readonly Dictionary<int, Job> _jobs = [];
    private readonly Lock _gate = new();

    public async Task<(JsonElement Data, bool Failed)> StartAsync(string kind, Func<Job, Task<JsonObject>> work, CancellationToken ct)
    {
        Job job;
        Task turn;
        lock (_gate)
        {
            if (_jobs.Values.FirstOrDefault(j => !j.Work.IsCompleted) is { } busy)
                return (JsonSerializer.SerializeToElement(new { error = "Another job is running.", job = busy.Id, next = "Wait for it with ipt_status, or cancel it there." }), true);
            job = new Job(_jobs.Count + 1, kind);
            turn = job.UserTurn;
            job.Work = Task.Run(async () =>
            {
                try { return await work(job).ConfigureAwait(false); }
                catch (OperationCanceledException) { return new JsonObject { ["state"] = "cancelled" }; }
                catch (Exception ex) when (ex is not OutOfMemoryException) { return PackageActions.Failure(ex); }
                finally { job.End(); }
            });
            _jobs.Add(job.Id, job);
        }
        return await WaitAsync(job, turn, ct).ConfigureAwait(false);
    }

    /// <param name="before">Something that changes the job; the answer waits for what follows from it.</param>
    public async Task<(JsonElement Data, bool Failed)> StatusAsync(int id, bool cancel, CancellationToken ct, Action? before = null)
    {
        Job? job;
        lock (_gate) job = _jobs.GetValueOrDefault(id);
        if (job is null) return (JsonSerializer.SerializeToElement(new { error = "Unknown job. Jobs end when the client closes the server." }), true);
        var turn = job.UserTurn;
        if (cancel) await job.Stop.CancelAsync().ConfigureAwait(false);
        if (!job.Work.IsCompleted) before?.Invoke();
        return await WaitAsync(job, turn, ct).ConfigureAwait(false);
    }

    private async Task<(JsonElement, bool)> WaitAsync(Job job, Task turn, CancellationToken ct)
    {
        await Task.WhenAny(job.Work, turn, Task.Delay(wait, ct)).ConfigureAwait(false);
        var answer = new JsonObject { ["schema"] = 1, ["job"] = job.Id, ["kind"] = job.Kind, ["seconds"] = job.Seconds };
        if (!job.Work.IsCompleted)
        {
            answer["state"] = job.Stop.IsCancellationRequested ? "cancelling" : "running";
            answer["stage"] = job.Stage;
            answer["next"] = job.Next;
            return (JsonSerializer.SerializeToElement(answer), false);
        }
        var result = await job.Work.ConfigureAwait(false);
        foreach (var (name, value) in result) answer[name] = value?.DeepClone();
        return (JsonSerializer.SerializeToElement(answer), answer["state"]?.ToString() == "failed");
    }

    public async ValueTask DisposeAsync()
    {
        List<Job> jobs;
        lock (_gate) jobs = [.. _jobs.Values];
        foreach (var job in jobs) await job.Stop.CancelAsync().ConfigureAwait(false);
        await Task.WhenAny(Task.WhenAll(jobs.Select(j => j.Work)), Task.Delay(TimeSpan.FromSeconds(10))).ConfigureAwait(false);
    }
}
