using FluentAssertions;
using StemCode.Infrastructure.Tools;

namespace StemCode.Tests.Infrastructure.Tools;

public sealed class WaylandComputerDesktopServiceTests
{
    [Theory]
    [InlineData("wayland", "wayland-0", true)]
    [InlineData("WAYLAND", null, true)]
    [InlineData(null, "wayland-1", true)]
    [InlineData("x11", null, false)]
    [InlineData(null, "", false)]
    public void DetectsWaylandWithoutUsingXWayland(string? session, string? display, bool expected)
        => WaylandComputerDesktopService.IsWayland(session, display).Should().Be(expected);

    [Fact]
    public void UsesInteractivePortalAndBoundedLocalImage()
    {
        string helper = WaylandComputerDesktopService.ScreenshotHelper;
        helper.Should().Contain("org.freedesktop.portal.Screenshot");
        helper.Should().Contain("'interactive': GLib.Variant('b', True)");
        helper.Should().Contain("handle != expected");
        helper.Should().Contain("os.O_NOFOLLOW");
        helper.Should().NotContain("org.freedesktop.portal.RemoteDesktop");
    }
}
