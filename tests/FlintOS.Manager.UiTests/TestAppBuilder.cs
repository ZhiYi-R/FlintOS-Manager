using Avalonia;
using Avalonia.Headless;
using FlintOS.Manager.App;

[assembly: AvaloniaTestApplication(typeof(FlintOS.Manager.UiTests.TestAppBuilder))]

namespace FlintOS.Manager.UiTests;

public static class TestAppBuilder
{
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<global::FlintOS.Manager.App.App>()
            .UseSkia()
            .WithInterFont()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions
            {
                UseHeadlessDrawing = false,
            });
}
