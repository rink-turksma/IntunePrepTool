using IntunePrepTool.Core.Ai;

namespace IntunePrepTool.Core.Tests;

public sealed class AiPromptTests
{
    [Fact]
    public void Every_tool_has_one_short_prompt()
    {
        Assert.Equal(McpTools.For(AiAccess.Upload).Order(), AiPrompts.All.Select(p => p.Tool).Order());
        Assert.All(AiPrompts.All, p =>
        {
            Assert.InRange(p.For("App 1.0.iptpkg").Length, 20, 85);
            Assert.StartsWith("IntunePrepTool: ", p.Text);
            Assert.DoesNotContain("{0}", p.For(null));
        });
    }

    [Fact]
    public void A_client_only_gets_prompts_for_what_it_may_do()
    {
        foreach (var access in Enum.GetValues<AiAccess>())
            Assert.Equal(McpTools.For(access).Count, AiPrompts.For(access).Count());
        Assert.Equal("IntunePrepTool: build \"Demo 1.0/Demo 1.0.iptpkg\".", AiPrompts.All.Single(p => p.Tool == "ipt_build").For("Demo 1.0/Demo 1.0.iptpkg"));
        Assert.Equal("IntunePrepTool: build [package].", AiPrompts.All.Single(p => p.Tool == "ipt_build").For(null));
    }
}
