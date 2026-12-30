using Avalonia;
using Xunit;

namespace Bearing.App.Tests;

/// <summary>
/// Which macOS renderers Bearing asks Avalonia to try, and in what order. The default leaves Metal out
/// (Avalonia #22297, see <see cref="AppBuilderFactory.MacRenderingModes"/>); the environment variable puts
/// it back for one launch. Pure — whether a renderer draws well is for a Mac to answer (§4.3).
/// </summary>
public class MacRenderingModesTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("opengl")]
    [InlineData("vulkan")]   // not a macOS renderer: an unknown word is the default, never an empty list
    public void The_default_is_OpenGL_then_software_and_never_Metal(string? requested)
        => Assert.Equal(
            new[] { AvaloniaNativeRenderingMode.OpenGl, AvaloniaNativeRenderingMode.Software },
            AppBuilderFactory.MacRenderingModes(requested));

    [Theory]
    [InlineData("metal")]
    [InlineData(" Metal ")]
    public void Metal_can_be_asked_for_and_keeps_its_fallbacks(string requested)
        => Assert.Equal(
            new[]
            {
                AvaloniaNativeRenderingMode.Metal, AvaloniaNativeRenderingMode.OpenGl,
                AvaloniaNativeRenderingMode.Software,
            },
            AppBuilderFactory.MacRenderingModes(requested));

    [Fact]
    public void Software_alone_can_be_asked_for()
        => Assert.Equal(
            new[] { AvaloniaNativeRenderingMode.Software },
            AppBuilderFactory.MacRenderingModes("software"));
}
