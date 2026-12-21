using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace IntunePrepTool.Core.Packaging;

/// <summary>Manifest identity only. Reading an archive does not install it or validate its signature.</summary>
public sealed record MsixMetadata(string Name, string Publisher, string Version, string FamilyName,
    string Architectures, bool IsBundle, string? ApplicationVersion)
{
    public string? SuggestedMinimum(InstallContext context) =>
        !IsBundle || context == InstallContext.User || ApplicationVersion == Version ? ApplicationVersion : null;

    public static bool ValidVersion(string version) =>
        version.Split('.') is { Length: 4 } parts && parts.All(p => ushort.TryParse(p,
            System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out _));

    public static MsixMetadata Read(string path)
    {
        bool bundle = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".msixbundle" or ".appxbundle" => true,
            ".msix" or ".appx" => false,
            _ => throw new InvalidDataException("Choose an MSIX, Appx or bundle file.")
        };
        var manifest = bundle ? "AppxMetadata/AppxBundleManifest.xml" : "AppxManifest.xml";
        using var archive = ZipFile.OpenRead(path);
        var entries = archive.Entries.Where(e => e.FullName.Replace('\\', '/')
            .Equals(manifest, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (entries.Length != 1) throw new InvalidDataException($"Expected one {manifest}.");
        const int limit = 4 * 1024 * 1024;
        if (entries[0].Length > limit) throw new InvalidDataException("The manifest exceeds 4 MiB.");
        using var stream = entries[0].Open();
        using var reader = XmlReader.Create(stream, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = limit
        });
        XElement root;
        try { root = XElement.Load(reader); }
        catch (XmlException ex) { throw new InvalidDataException("Invalid package manifest.", ex); }
        if (root.Name.LocalName != (bundle ? "Bundle" : "Package"))
            throw new InvalidDataException("The manifest does not match the selected package type.");
        var ns = root.Name.Namespace;
        var identities = root.Elements(ns + "Identity").Take(2).ToArray();
        if (identities.Length != 1) throw new InvalidDataException("Expected one package identity.");
        var identity = identities[0];
        var name = Required(identity, "Name");
        var publisher = Required(identity, "Publisher");
        var version = ReadVersion(identity);
        string? appVersion = version;
        var architectures = (string?)identity.Attribute("ProcessorArchitecture") ?? "neutral";
        if (bundle)
        {
            var apps = root.Element(ns + "Packages")?.Elements(ns + "Package")
                .Where(e => (string?)e.Attribute("Type") == "application").ToArray() ?? [];
            if (apps.Length == 0) throw new InvalidDataException("No application packages in this bundle.");
            architectures = string.Join(", ", apps.Select(e => (string?)e.Attribute("Architecture") ?? "neutral")
                .Distinct(StringComparer.OrdinalIgnoreCase));
            var versions = apps.Select(ReadVersion).Distinct().ToArray();
            appVersion = versions.Length == 1 ? versions[0] : null;
        }
        return new(name, publisher, version, Family(name, publisher), architectures, bundle, appVersion);
    }

    private static string Required(XElement element, string attribute) =>
        (string?)element.Attribute(attribute) is { Length: > 0 } value ? value :
            throw new InvalidDataException($"Missing manifest attribute: {attribute}.");

    private static string ReadVersion(XElement element)
    {
        var version = Required(element, "Version");
        return ValidVersion(version) ? version : throw new InvalidDataException("Invalid manifest version.");
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PackageId
    {
        public uint Reserved;
        public uint ProcessorArchitecture;
        public ulong Version;
        public string Name;
        public string Publisher;
        public string ResourceId;
        public string? PublisherId;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int PackageFamilyNameFromId(ref PackageId id, ref uint length, StringBuilder buffer);

    private static string Family(string name, string publisher)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("MSIX identity requires Windows.");
        var id = new PackageId { Name = name, Publisher = publisher, ResourceId = "", ProcessorArchitecture = 11 };
        var buffer = new StringBuilder(128);
        uint length = (uint)buffer.Capacity;
        var error = PackageFamilyNameFromId(ref id, ref length, buffer);
        if (error != 0) throw new InvalidDataException($"Windows could not resolve the package family (error {error}).");
        return buffer.ToString();
    }
}
