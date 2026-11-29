namespace NativeWebView.Controls;

internal interface INativeWebViewCompositedBackend
{
    INativeWebViewCompositedPresenter CreateCompositedPresenter(NativeWebView owner);
}

internal interface INativeWebViewCompositedPresenter : IDisposable
{
    bool IsSupported { get; }
    bool IsComposited { get; }
    void Update();
}
