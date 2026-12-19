using Microsoft.UI.Xaml;

namespace WhyFi;

public partial class App : Application
{
    Window? _window;

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, e) => SelfTest.Log($"Unhandled: {e.Exception}");
        if (Environment.GetEnvironmentVariable("WHYFI_TRACE") == "1")
        {
            AppDomain.CurrentDomain.FirstChanceException += (_, e) => SelfTest.Log($"TRACE first-chance: {e.Exception.GetType()}: {e.Exception.Message}\n{Environment.StackTrace}");
            DebugSettings.XamlResourceReferenceFailed += (_, e) => SelfTest.Log($"TRACE resource failed: {e.Message}");
            DebugSettings.BindingFailed += (_, e) => SelfTest.Log($"TRACE binding failed: {e.Message}");
            AppDomain.CurrentDomain.UnhandledException += (_, e) => SelfTest.Log($"TRACE domain unhandled: {e.ExceptionObject}");
        }
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        if (Environment.GetCommandLineArgs().Contains("--self-test"))
        {
            _window = SelfTest.Run();
            return;
        }
        _window = new MainWindow(startLoops: Environment.GetEnvironmentVariable("WHYFI_EXP") != "noloops");
        _window.Activate();
    }
}
