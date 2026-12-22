using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace IntunePrepTool.Core.Building;

/// <summary>
/// Runs blocking file calls in such a way that Cancel also works while Windows waits for a network path.
/// A lost share can hold a call for a minute or longer; Windows is then asked to abort the call.
/// Exception: Windows doesn't abort the first connection to a server that doesn't answer (about 20 seconds).
/// Only for reading and for writing to a private staging folder, never for cleaning up or the final move.
/// </summary>
public static class BlockingIo
{
    // An ordinary cancellation is handled by the token checks. Only a call that hangs is aborted.
    private const int GraceMilliseconds = 250;

    public static void Run(Action action, CancellationToken token) =>
        Run<object?>(() => { action(); return null; }, token);

    public static T Run<T>(Func<T> action, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows() || !token.CanBeCanceled) return action();

        using var thread = OpenThread(1, false, GetCurrentThreadId()); // THREAD_TERMINATE, required by CancelSynchronousIo
        if (thread.IsInvalid) return action();
        var gate = new object();
        var running = true;
        using var registration = token.UnsafeRegister(_ => Task.Factory.StartNew(() =>
        {
            Thread.Sleep(GraceMilliseconds);
            while (true)
            {
                // The lock guarantees that no call is aborted after this operation has ended.
                lock (gate)
                {
                    if (!running) return;
                    CancelSynchronousIo(thread);
                }
                Thread.Sleep(50); // the next call of the same operation can hang as well
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default), null);
        try
        {
            var result = action();
            token.ThrowIfCancellationRequested(); // File.Exists answers "false" when the call was aborted
            return result;
        }
        catch (Exception ex) when (token.IsCancellationRequested && ex is IOException or UnauthorizedAccessException)
        {
            throw new OperationCanceledException("Cancelled.", ex, token);
        }
        finally
        {
            lock (gate) running = false;
        }
    }

    /// <summary>True for errors of a dropped or unreachable network connection, which can be gone a moment later.</summary>
    public static bool IsConnectionLoss(Exception ex) =>
        ex is IOException && (ex.HResult & 0xFFFF0000) == 0x80070000 &&
        (ex.HResult & 0xFFFF) is 53 or 54 or 55 or 59 or 64 or 121 or 1231 or 1232 or 1236 or 1237;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeAccessTokenHandle OpenThread(uint access, bool inherit, uint threadId);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CancelSynchronousIo(SafeAccessTokenHandle thread);
}
