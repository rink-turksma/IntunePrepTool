using IntunePrepTool.Core.Packaging;

namespace IntunePrepTool.Core.Tests;

public sealed class PackageSearchTests
{
    [Fact]
    public void Store_accepts_product_urls_and_keeps_agreements_opt_in()
    {
        var cmd = PackageSearch.Command(CatalogSource.Store, "https://apps.microsoft.com/detail/9NKSQGP7F2NH?hl=nl", false);
        Assert.Contains("9NKSQGP7F2NH", cmd.ArgumentList);
        Assert.Throws<ArgumentException>(() => PackageSearch.StoreQuery("https://example.com/9NKSQGP7F2NH"));
        var download = PackageSearch.DownloadCommand(CatalogSource.Store, "9NKSQGP7F2NH", null, @"C:\Demo Folder", false);
        Assert.Contains("--skip-license", download.ArgumentList);
        Assert.Contains(@"C:\Demo Folder", download.ArgumentList);
        Assert.DoesNotContain(download.ArgumentList, s => s.Contains("accept"));
    }

    [Fact]
    public async Task Isolated_download_requires_a_successful_exit_and_a_file()
    {
        var root = Directory.CreateTempSubdirectory("ipt-download");
        try
        {
            Task<string> Run(bool write, int code) => PackageSearch.DownloadAsync(CatalogSource.Winget,
                "Example.App", "1.0", root.FullName, false, default, new Progress<string>(), (start, _, _) =>
                {
                    var args = start.ArgumentList;
                    Assert.Equal("download", args.First());
                    Assert.Contains("1.0", args);
                    var folder = args[args.IndexOf("--download-directory") + 1];
                    if (write) File.WriteAllText(Path.Combine(folder, "example.msi"), "sample");
                    return Task.FromResult(("", "", code));
                });
            var first = await Run(true, 0);
            Assert.NotEqual(first, await Run(true, 0));
            await Assert.ThrowsAsync<IOException>(() => Run(false, 0));
            await Assert.ThrowsAsync<InvalidOperationException>(() => Run(true, 1));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void Query_uses_a_single_argument_and_no_install_or_agreement_flags()
    {
        foreach (var source in Enum.GetValues<CatalogSource>())
        {
            var cmd = PackageSearch.Command(source, "Visual Studio", false);
            Assert.Equal("search", cmd.ArgumentList.First());
            Assert.Contains("Visual Studio", cmd.ArgumentList);
            Assert.DoesNotContain(cmd.ArgumentList, item => item.Contains("accept"));
            Assert.Throws<ArgumentException>(() => PackageSearch.Command(source, "--help", false));
        }
    }

    [Fact]
    public void Parse_localized_table_and_versions()
    {
        var result = PackageSearch.Parse(CatalogSource.Winget, """
            Naam            Id                Versie
            ----------------------------------------
            Example App     Example.App       1.0.0
            Truncated       Example.TooLon…   2
            """, null);
        Assert.Equal(new CatalogItem("Example App", "Example.App", "1.0.0"), Assert.Single(result));
        Assert.Equal(2, PackageSearch.Parse(CatalogSource.Winget, "Versie\r\n------\r\n3.2\r\n1.0", "Example.App").Count);
    }

    [Fact]
    public void Chocolatey_warnings_are_not_packages()
    {
        var result = PackageSearch.Parse(CatalogSource.Chocolatey, "warning\r\ndemo|2.0\r\nbad | entry", null);
        Assert.Equal("demo", Assert.Single(result).Id);
    }
}
