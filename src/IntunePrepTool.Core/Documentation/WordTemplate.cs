using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace IntunePrepTool.Core.Documentation;

/// <summary>
/// Fills a Word template (.docx or .dotx). Fields look like {{Package.Name}}. Everything between a paragraph {{#Apps}} and
/// a paragraph {{/Apps}} is repeated per Win32 app. A table row (or, outside a table, a paragraph) with a list field such as
/// {{Install.Title}} is repeated per item. The template itself is never changed and macros are not accepted.
/// </summary>
public static partial class WordTemplate
{
    private const string AppsStart = "{{#Apps}}", AppsEnd = "{{/Apps}}";
    private const long MaxSize = 50 * 1024 * 1024;
    private static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private static readonly XNamespace W14 = "http://schemas.microsoft.com/office/word/2010/wordml";

    [GeneratedRegex(@"\{\{\s*([^{}]+?)\s*\}\}")]
    private static partial Regex Field();

    public static byte[] Default()
    {
        using var stream = typeof(WordTemplate).Assembly.GetManifestResourceStream("IntunePrepTool.DefaultTemplate.docx")!;
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    public static byte[] Read(string path)
    {
        if (Path.GetExtension(path).ToLowerInvariant() is not (".docx" or ".dotx"))
            throw new InvalidDataException("Choose a Word document (.docx) or template (.dotx). Files with macros are not supported.");
        if (new FileInfo(path).Length > MaxSize) throw new InvalidDataException("The template is larger than 50 MB.");
        return File.ReadAllBytes(path);
    }

    /// <summary>Problems that make the result incomplete, for example a misspelled field. Throws when it is no usable Word file.</summary>
    public static IReadOnlyList<string> Check(byte[] template)
    {
        var known = PackageDocument.PackageFields.Concat(PackageDocument.AppFields)
            .Concat(PackageDocument.Lists.SelectMany(l => PackageDocument.ItemFields.Select(f => $"{l}.{f}"))).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var problems = new List<string>();
        var found = false;
        using var zip = Open(template);
        foreach (var part in Parts(zip))
        {
            var root = Load(part).Root!;
            var inside = false;
            foreach (var paragraph in root.Descendants(W + "p").ToList())
                foreach (Match match in Field().Matches(string.Concat(Texts(paragraph).Select(t => t.Value))))
                {
                    var name = match.Groups[1].Value;
                    found = true;
                    if (name is "#Apps" or "/Apps") { inside = name[0] == '#'; continue; }
                    if (!known.Contains(name)) problems.Add($"Unknown field {match.Value}.");
                    else if (!inside && !PackageDocument.PackageFields.Contains(name, StringComparer.OrdinalIgnoreCase))
                        problems.Add($"{match.Value} belongs between {AppsStart} and {AppsEnd}.");
                }
            _ = Blocks(root, problems);
        }
        if (!found) problems.Add("The template has no fields, so the document would be the same for every package.");
        return problems.Distinct().ToList();
    }

    public static byte[] Fill(byte[] template, PackageDocument data)
    {
        using var output = new MemoryStream();
        using (var source = Open(template))
        using (var target = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            var parts = Parts(source).Select(p => p.FullName).ToHashSet();
            foreach (var entry in source.Entries.Where(e => !e.FullName.EndsWith('/')))
            {
                using var write = target.CreateEntry(entry.FullName, CompressionLevel.Optimal).Open();
                if (parts.Contains(entry.FullName))
                {
                    var xml = Load(entry);
                    Fill(xml.Root!, data);
                    Save(xml, write);
                }
                else if (entry.FullName == "[Content_Types].xml")
                {
                    var xml = Load(entry); // a .dotx becomes an ordinary document
                    foreach (var type in xml.Root!.Elements().Attributes("ContentType").Where(a => a.Value.EndsWith("wordprocessingml.template.main+xml", StringComparison.Ordinal)))
                        type.Value = type.Value.Replace("template.main+xml", "document.main+xml");
                    Save(xml, write);
                }
                else
                {
                    using var read = entry.Open();
                    read.CopyTo(write);
                }
            }
        }
        return output.ToArray();
    }

    private static ZipArchive Open(byte[] template)
    {
        ZipArchive zip;
        try { zip = new ZipArchive(new MemoryStream(template, writable: false), ZipArchiveMode.Read); }
        catch (InvalidDataException) { throw new InvalidDataException("This is not a Word document. A document with a password can't be used either."); }
        if (zip.GetEntry("word/document.xml") is null) throw new InvalidDataException("This is not a Word document (word/document.xml is missing).");
        if (zip.Entries.Any(e => e.FullName.EndsWith("vbaProject.bin", StringComparison.OrdinalIgnoreCase))) throw new InvalidDataException("Templates with macros are not supported.");
        if (zip.Entries.Sum(e => e.Length) > 4 * MaxSize) throw new InvalidDataException("The template is too large.");
        return zip;
    }

    private static IEnumerable<ZipArchiveEntry> Parts(ZipArchive zip) => zip.Entries.Where(e => PartName().IsMatch(e.FullName));

    [GeneratedRegex(@"^word/(document|header\d*|footer\d*)\.xml$")]
    private static partial Regex PartName();

    private static XDocument Load(ZipArchiveEntry entry)
    {
        using var stream = entry.Open();
        using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        try { return XDocument.Load(reader, LoadOptions.PreserveWhitespace); }
        catch (XmlException ex) { throw new InvalidDataException($"The Word document is damaged ({entry.FullName}).", ex); }
    }

    private static void Save(XDocument xml, Stream stream)
    {
        using var writer = XmlWriter.Create(stream, new XmlWriterSettings { Encoding = new UTF8Encoding(false) });
        xml.Save(writer);
    }

    // The text elements of this paragraph itself, not of a text box inside it.
    private static List<XElement> Texts(XElement paragraph) =>
        paragraph.Descendants(W + "t").Where(t => t.Ancestors(W + "p").First() == paragraph).ToList();

    private static string TextOf(XElement element) => string.Concat(element.Descendants(W + "t").Select(t => t.Value));

    private static List<(XElement Start, XElement End)> Blocks(XElement root, List<string>? problems)
    {
        var blocks = new List<(XElement, XElement)>();
        XElement? start = null;
        foreach (var paragraph in root.Descendants(W + "p"))
        {
            var text = TextOf(paragraph).Trim();
            if (text == AppsStart)
            {
                if (start is not null) problems?.Add($"{AppsStart} is used twice without {AppsEnd}.");
                start = paragraph;
            }
            else if (text == AppsEnd)
            {
                if (start is null || start.Parent != paragraph.Parent) problems?.Add($"{AppsEnd} has no matching {AppsStart} at the same level.");
                else blocks.Add((start, paragraph));
                start = null;
            }
            else if (text.Contains(AppsStart, StringComparison.Ordinal) || text.Contains(AppsEnd, StringComparison.Ordinal))
                problems?.Add($"Put {AppsStart} and {AppsEnd} in a paragraph of their own.");
        }
        if (start is not null) problems?.Add($"{AppsStart} has no {AppsEnd}.");
        return blocks;
    }

    private static void Fill(XElement root, PackageDocument data)
    {
        foreach (var (start, end) in Blocks(root, null))
        {
            var content = start.ElementsAfterSelf().TakeWhile(e => e != end).ToList();
            var first = true;
            foreach (var app in data.Apps)
            {
                var host = new XElement(W + "body", content); // copies the elements
                if (!first) RemoveIds(host);
                first = false;
                foreach (var list in PackageDocument.Lists) Repeat(host, list, app.Lists[list]);
                Replace(host, app.Fields);
                end.AddBeforeSelf(host.Elements());
            }
            foreach (var element in content) element.Remove();
            start.Remove();
            // Word needs a paragraph after a table at the end of the document or of a table cell.
            if (end.ElementsAfterSelf().FirstOrDefault()?.Name == W + "p") end.Remove();
            else end.Elements().Where(e => e.Name != W + "pPr").Remove();
        }
        Replace(root, data.Fields);
    }

    private static void Repeat(XElement host, string list, IReadOnlyList<DocumentItem> items)
    {
        if (items.Count == 0) items = [new("None", "", "")];
        var used = host.Descendants(W + "p").Where(p => Field().Matches(string.Concat(Texts(p).Select(t => t.Value)))
            .Any(m => m.Groups[1].Value.StartsWith(list + ".", StringComparison.OrdinalIgnoreCase))).ToList();
        foreach (var template in used.Select(p => p.Ancestors(W + "tr").FirstOrDefault() ?? p).Distinct().ToList())
        {
            for (var i = 0; i < items.Count; i++)
            {
                var copy = new XElement(W + "body", template);
                if (i > 0) RemoveIds(copy);
                Replace(copy, new Dictionary<string, string>
                {
                    [list + ".Number"] = items[i].Type.Length == 0 ? "–" : (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture),
                    [list + ".Title"] = items[i].Title, [list + ".Type"] = items[i].Type, [list + ".Details"] = items[i].Details
                });
                template.AddBeforeSelf(copy.Elements());
            }
            template.Remove();
        }
    }

    // Word gives these a unique number per document.
    private static void RemoveIds(XElement copy)
    {
        copy.Descendants().Attributes().Where(a => a.Name == W14 + "paraId" || a.Name == W14 + "textId").Remove();
        copy.Descendants().Where(e => e.Name == W + "bookmarkStart" || e.Name == W + "bookmarkEnd" || e.Name == W + "id" && e.Parent?.Name == W + "sdtPr").Remove();
    }

    // Word often splits a field over several runs. The value goes where the field starts, with the formatting used there.
    private static void Replace(XElement root, IReadOnlyDictionary<string, string> values)
    {
        foreach (var paragraph in root.Descendants(W + "p").ToList())
        {
            var texts = Texts(paragraph);
            foreach (var match in Field().Matches(string.Concat(texts.Select(t => t.Value))).Reverse())
            {
                if (values.FirstOrDefault(v => v.Key.Equals(match.Groups[1].Value, StringComparison.OrdinalIgnoreCase)) is not { Key: not null } field) continue;
                var position = 0;
                foreach (var text in texts)
                {
                    var (from, to) = (Math.Max(match.Index, position), Math.Min(match.Index + match.Length, position + text.Value.Length));
                    var length = text.Value.Length;
                    if (from < to)
                    {
                        var value = from == match.Index ? Clean(field.Value) : string.Empty;
                        text.Value = text.Value[..(from - position)] + value + text.Value[(to - position)..];
                        text.SetAttributeValue(XNamespace.Xml + "space", "preserve");
                    }
                    position += length;
                }
            }
            foreach (var text in texts.Where(t => t.Value.Contains('\n')))
            {
                var lines = text.Value.Split('\n');
                text.ReplaceWith(lines.SelectMany((line, i) => new[]
                {
                    i == 0 ? null : new XElement(W + "br"),
                    new XElement(W + "t", new XAttribute(XNamespace.Xml + "space", "preserve"), line)
                }).OfType<XElement>());
            }
        }
    }

    private static string Clean(string value) => string.Concat(value.ReplaceLineEndings("\n").Where(c => c == '\n' || c == '\t' || XmlConvert.IsXmlChar(c) || char.IsSurrogate(c)));
}
