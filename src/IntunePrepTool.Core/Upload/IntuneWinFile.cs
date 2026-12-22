using System.IO.Compression;
using System.Xml.Linq;

namespace IntunePrepTool.Core.Upload;

/// <summary>Encryption info Intune needs to decrypt the uploaded content (from Detection.xml).</summary>
public sealed record IntuneWinEncryption(string EncryptionKey, string MacKey, string InitializationVector, string Mac,
    string ProfileIdentifier, string FileDigest, string FileDigestAlgorithm);

/// <summary>
/// A .intunewin file: a zip with IntuneWinPackage/Metadata/Detection.xml (sizes and encryption keys) and
/// IntuneWinPackage/Contents/&lt;FileName&gt; (the encrypted content that is uploaded to Azure Storage).
/// </summary>
public sealed record IntuneWinFile(string Path, string SetupFile, string ContentFileName, long UnencryptedSize, IntuneWinEncryption Encryption)
{
    public const string DetectionEntry = "IntuneWinPackage/Metadata/Detection.xml";

    public static IntuneWinFile Read(string path)
    {
        using var zip = ZipFile.OpenRead(path);
        var entry = zip.GetEntry(DetectionEntry) ?? throw new InvalidDataException($"{System.IO.Path.GetFileName(path)} is not a .intunewin file (Detection.xml missing).");
        XDocument xml;
        using (var stream = entry.Open()) xml = XDocument.Load(stream);
        var root = xml.Root ?? throw new InvalidDataException("Detection.xml is empty.");
        string Value(XContainer parent, string name) =>
            parent.Elements().FirstOrDefault(e => e.Name.LocalName == name)?.Value.Trim()
            ?? throw new InvalidDataException($"Detection.xml has no {name}.");
        var encryption = root.Elements().FirstOrDefault(e => e.Name.LocalName == "EncryptionInfo")
                         ?? throw new InvalidDataException("Detection.xml has no EncryptionInfo.");
        return new IntuneWinFile(
            path,
            Value(root, "SetupFile"),
            Value(root, "FileName"),
            long.Parse(Value(root, "UnencryptedContentSize"), System.Globalization.CultureInfo.InvariantCulture),
            new IntuneWinEncryption(
                Value(encryption, "EncryptionKey"), Value(encryption, "MacKey"), Value(encryption, "InitializationVector"),
                Value(encryption, "Mac"), Value(encryption, "ProfileIdentifier"), Value(encryption, "FileDigest"),
                Value(encryption, "FileDigestAlgorithm")));
    }

    /// <summary>Copies the encrypted content to a temporary file and returns its path (delete it after the upload).</summary>
    public string ExtractContent(IProgress<string>? progress = null, CancellationToken token = default)
    {
        var target = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"ipt-upload-{Guid.NewGuid():N}.bin");
        var complete = false;
        try
        {
            Building.BlockingIo.Run(() => Extract(target, progress, token), token);
            complete = true;
            return target;
        }
        finally
        {
            if (!complete) File.Delete(target); // several GB, also after Cancel or a full disk
        }
    }

    internal static void RequireSpace(long needed, long? free)
    {
        if (free < needed)
            throw new IOException($"Not enough space for the temporary upload file: {needed / 1048576d:N0} MB needed, {free / 1048576d:N0} MB free in {System.IO.Path.GetTempPath()}.");
    }

    private void Extract(string target, IProgress<string>? progress, CancellationToken token)
    {
        using var zip = ZipFile.OpenRead(Path);
        var entry = zip.GetEntry($"IntuneWinPackage/Contents/{ContentFileName}")
                    ?? throw new InvalidDataException($"The encrypted content {ContentFileName} is missing in the .intunewin.");
        RequireSpace(entry.Length, Building.IntuneWinBuilder.FreeSpace(System.IO.Path.GetTempPath()));
        using var source = entry.Open();
        using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1);
        var buffer = new byte[1024 * 1024];
        var clock = System.Diagnostics.Stopwatch.StartNew();
        long done = 0;
        int count;
        while ((count = source.Read(buffer)) > 0)
        {
            token.ThrowIfCancellationRequested();
            output.Write(buffer, 0, count);
            done += count;
            if (clock.ElapsedMilliseconds < 2000) continue;
            progress?.Report($"Preparing the upload… {done / 1048576d:N0} of {entry.Length / 1048576d:N0} MB");
            clock.Restart();
        }
        if (done != entry.Length) throw new InvalidDataException($"The encrypted content of {System.IO.Path.GetFileName(Path)} is incomplete.");
    }
}
