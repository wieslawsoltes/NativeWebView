using NativeWebView.Platform.Windows;

namespace NativeWebView.Core.Tests;

public sealed class WindowsNavigationTests
{
    [Theory]
    [InlineData("http://example.test/Search?name=O'Brien#Part", "http://example.test/Search?name=O%27Brien#Part")]
    [InlineData("https://bücher.test/Some%2FPath?name=O'Brien", "https://xn--bcher-kva.test/Some%2FPath?name=O%27Brien")]
    [InlineData("https://example.test/O'Brien?name=O%27Brien", "https://example.test/O'Brien?name=O%27Brien")]
    [InlineData("file://localhost/C:/page.html#Part", "file:///C:/page.html#Part")]
    [InlineData("file://example.test/share/page.html", "file://example.test/share/page.html")]
    public void RuntimeNavigationUri_MatchesTheBrowserAddress(string requested, string expected)
    {
        var result = WindowsNativeWebViewBackend.NormalizeRuntimeNavigationUri(new Uri(requested));

        Assert.Equal(expected, result.AbsoluteUri);
    }

    [Fact]
    public void Navigate_RejectsRelativeAddressBeforeReplacingTheQueuedNavigation()
    {
        if (!OperatingSystem.IsWindows())
            return;

        using var backend = new WindowsNativeWebViewBackend();
        var page = new Uri("https://example.test/page");
        backend.Navigate(page);

        Assert.Throws<ArgumentException>(() => backend.Navigate(new Uri("other-page", UriKind.Relative)));
        Assert.Equal(page, backend.CurrentUrl);
    }

    [Fact]
    public void Navigate_ScriptUrlLeavesTheQueuedDocumentInPlace()
    {
        if (!OperatingSystem.IsWindows())
            return;

        using var backend = new WindowsNativeWebViewBackend();
        var page = new Uri("https://example.test/page");
        backend.Navigate(page);

        backend.Navigate(new Uri("javascript:void(0)"));

        Assert.Equal(page, backend.CurrentUrl);
    }
}
