using Avalonia;
using Avalonia.Headless;
using CrossSvn.Gui;

[assembly: AvaloniaTestApplication(typeof(CrossSvn.Tests.HeadlessTestAppBuilder))]

namespace CrossSvn.Tests;

public static class HeadlessTestAppBuilder
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>()
        .UseSkia()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions
        {
            UseHeadlessDrawing = false
        })
        .WithInterFont();
}
