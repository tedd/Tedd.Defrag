using Tedd.Maui;

namespace Tedd.Defrag.Desktop;
public static class MauiProgram
{
    public static MauiApp CreateMauiApp() => MauiApp.CreateBuilder().UseMauiApp<App>().UseTeddWriteableBitmap()
        .ConfigureMauiHandlers(handlers => handlers.AddHandler<GpuCanvasView, GpuCanvasViewHandler>())
        .ConfigureFonts(fonts => { fonts.AddFont("OpenSans-Regular.ttf", "OpenSansRegular"); fonts.AddFont("OpenSans-Semibold.ttf", "OpenSansSemibold"); }).Build();
}
