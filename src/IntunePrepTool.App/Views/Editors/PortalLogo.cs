using System.Diagnostics;
using System.Drawing.Imaging;
using IntunePrepTool.Core.Configuration;

namespace IntunePrepTool.App.Views.Editors;

internal static class PortalLogo
{
    internal static byte[] Import(string path)
    {
        switch (Path.GetExtension(path).ToLowerInvariant())
        {
            case ".png":
            case ".jpeg":
            case ".jpg":
                return Encode(path);
            case ".webp":
                return DecodeWebP(path);
            default:
                throw new InvalidDataException("Choose a JPG, PNG or WebP image.");
        }
    }

    private static byte[] Encode(string path)
    {
        using var input = Image.FromFile(path);
        if (!input.RawFormat.Equals(ImageFormat.Png) && !input.RawFormat.Equals(ImageFormat.Jpeg))
            throw new InvalidDataException("This file is not a PNG or JPEG image.");
        using var bitmap = new Bitmap(input);
        using var stream = new MemoryStream();
        bitmap.Save(stream, ImageFormat.Png);
        return stream.ToArray();
    }

    private static byte[] DecodeWebP(string path)
    {
        var tool = Path.Combine(AppPaths.ToolsFolder, "libwebp", "dwebp.exe");
        var legacy = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "IntunePrepTool", "libwebp");
        if (!File.Exists(tool) && Directory.Exists(legacy))
            tool = Directory.EnumerateFiles(legacy, "dwebp.exe", SearchOption.AllDirectories).FirstOrDefault() ?? tool;
        if (!File.Exists(tool))
            throw new FileNotFoundException("Install WebP image converter (libwebp) on the Prerequisites page first.");
        var temp = Directory.CreateTempSubdirectory("ipt-logo-").FullName;
        try
        {
            var output = Path.Combine(temp, "logo.png");
            using var process = Process.Start(new ProcessStartInfo(tool)
            {
                UseShellExecute = false, CreateNoWindow = true,
                ArgumentList = { Path.GetFullPath(path), "-o", output }
            }) ?? throw new InvalidOperationException("Could not start the WebP converter.");
            if (!process.WaitForExit(30000))
            {
                process.Kill();
                process.WaitForExit();
                throw new TimeoutException("The WebP converter timed out.");
            }
            if (process.ExitCode != 0 || !File.Exists(output))
                throw new InvalidDataException("Could not decode the WebP file. Choose a static WebP image.");
            return Encode(output);
        }
        finally { Directory.Delete(temp, true); }
    }
}
