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
    public string ExtractContent()
    {
        using var zip = ZipFile.OpenRead(Path);
        var entry = zip.GetEntry($"IntuneWinPackage/Contents/{ContentFileName}")
                    ?? throw new InvalidDataException($"The encrypted content {ContentFileName} is missing in the .intunewin.");
        var target = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"ipt-upload-{Guid.NewGuid():N}.bin");
        entry.ExtractToFile(target);
        return target;
    }
}
