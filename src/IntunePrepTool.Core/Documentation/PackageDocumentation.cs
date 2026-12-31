using IntunePrepTool.Core.Packaging;

namespace IntunePrepTool.Core.Documentation;

/// <param name="Problems">What is wrong in the template, for example a misspelled field. The document exists all the same.</param>
public sealed record CreatedDocument(string File, IReadOnlyList<string> Problems);

/// <summary>The Word document of a package, shared by the editor and the local MCP server.</summary>
public static class PackageDocumentation
{
    /// <summary>The file name without a number.</summary>
    public static string FileName(PackageProject project) =>
        string.Concat($"{project.FullName} documentation".Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)).Trim();

    /// <summary>
    /// Writes the document next to the package file. An earlier document can contain your own additions, so it is never replaced.
    /// </summary>
    public static CreatedDocument Create(PackageProject project, byte[] template, string author, CancellationToken ct = default)
    {
        var problems = WordTemplate.Check(template);
        var content = WordTemplate.Fill(template, new PackageDocument(project, author, DateTime.Now));
        var folder = Path.GetDirectoryName(Path.GetFullPath(project.FilePath!))!;
        var name = FileName(project);
        for (var number = 1; ; number++)
        {
            ct.ThrowIfCancellationRequested();
            var file = Path.Combine(folder, number == 1 ? $"{name}.docx" : $"{name} ({number}).docx");
            if (File.Exists(file)) continue;
            using var stream = new FileStream(file, FileMode.CreateNew);
            stream.Write(content);
            return new(file, problems);
        }
    }
}
