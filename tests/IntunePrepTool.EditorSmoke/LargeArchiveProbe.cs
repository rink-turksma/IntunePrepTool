using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using IntunePrepTool.Core.Building;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;
using IntunePrepTool.Core.Upload;

internal static class LargeArchiveProbe
{
    // Opt-in. Use only a newly generated local fixture, without an Intune connection.
    public static void Run(string tool)
    {
        if (!File.Exists(tool)) throw new FileNotFoundException("Missing Content Prep Tool.", tool);
        var root = Directory.CreateTempSubdirectory("ipt large archive ");
        string? encrypted = null;
        try
        {
            var project = new PackageProject { Name = "Large archive", FilePath = Path.Combine(root.FullName, "test.iptpkg") };
            var target = project.Targets.Single();
            var files = (FileFolderComponent)project.AddComponent(ComponentKind.FileFolder, target);
            const string name = "test payload.bin";
            files.Items.Add(new() { SourcePath = name, DestinationPath = @"%ProgramData%\IptDemo\test payload.bin" });
            var fixture = Path.Combine(PackageSources.Prepare(project, target), name);
            var data = new byte[1024 * 1024];
            var random = new Random(39);
            using (var output = File.Create(fixture))
                for (int i = 0; i < 256; i++)
                {
                    random.NextBytes(data);
                    output.Write(data);
                }

            var timer = Stopwatch.StartNew();
            var generated = new ScriptGenerator().Generate(project, project.GetWin32Apps().Single(), Path.Combine(root.FullName, "build"));
            Console.WriteLine($"256 MiB fixture. Prepare scripts and copy: {timer.Elapsed.TotalSeconds:F2}s.");
            var destination = Path.Combine(root.FullName, "output");
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
            timer.Restart();
            var archive = new IntuneWinBuilder(tool).BuildAsync(generated.SourceFolder, "install.ps1", destination,
                cancellationToken: timeout.Token).GetAwaiter().GetResult();
            Console.WriteLine($"Build: {timer.Elapsed.TotalSeconds:F2}s, {new FileInfo(archive).Length:N0} bytes.");

            timer.Restart();
            var package = IntuneWinFile.Read(archive);
            if (package.SetupFile != "install.ps1") throw new InvalidDataException("Unexpected setup file.");
            encrypted = package.ExtractContent();
            var inner = Path.Combine(root.FullName, "fixture.zip");
            ReadFixture(package, encrypted, inner);
            using var zip = ZipFile.OpenRead(inner);
            var expected = new[] { fixture, generated.InstallScript, generated.UninstallScript, generated.DetectionScript };
            if (zip.Entries.Count != expected.Length) throw new InvalidDataException("Unexpected file count.");
            foreach (var original in expected)
            {
                var entry = zip.Entries.Single(e => e.FullName == Path.GetFileName(original));
                using var input = File.OpenRead(original);
                using var packaged = entry.Open();
                if (entry.Length != input.Length || !SHA256.HashData(input).SequenceEqual(SHA256.HashData(packaged)))
                    throw new InvalidDataException($"Archive mismatch for {entry.Name}.");
            }
            Console.WriteLine($"Extract and check payload and all three scripts: {timer.Elapsed.TotalSeconds:F2}s.");
        }
        finally
        {
            try { if (encrypted != null) File.Delete(encrypted); }
            finally { root.Delete(true); }
        }
        if (Directory.Exists(root.FullName) || File.Exists(encrypted))
            throw new IOException("Temporary test files remain.");
        Console.WriteLine("Temporary test folder and extracted content removed.");
    }

    private static void ReadFixture(IntuneWinFile package, string encrypted, string inner)
    {
        var info = package.Encryption;
        using var input = File.OpenRead(encrypted);
        using var aes = Aes.Create();
        aes.Key = Convert.FromBase64String(info.EncryptionKey);
        aes.IV = Convert.FromBase64String(info.InitializationVector);
        input.Position = Convert.FromBase64String(info.Mac).Length + aes.IV.Length;
        using (var plain = new CryptoStream(input, aes.CreateDecryptor(), CryptoStreamMode.Read))
        using (var output = File.Create(inner)) plain.CopyTo(output);
        using var file = File.OpenRead(inner);
        if (file.Length != package.UnencryptedSize || Convert.ToBase64String(SHA256.HashData(file)) != info.FileDigest)
            throw new InvalidDataException("Unexpected archive size or digest.");
    }
}
