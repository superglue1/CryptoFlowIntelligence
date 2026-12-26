using CFI.Application.Services;

namespace CFI.Application.Tests;

public class PromptLoaderTests
{
    [Theory]
    [InlineData("B", "demo-base")]
    [InlineData("B_Candle", "demo-base+demo-candle")]
    [InlineData("C_Candle_Pullback", "demo-base+demo-pullback")]
    public void Composes_a_prompt_for_every_strategy_family(string strategy, string version)
    {
        var prompt = PromptLoader.For(strategy);

        Assert.Equal(version, prompt.Version);
        Assert.DoesNotContain("{{", prompt.Text);
    }
}
