using Microsoft.UI.Xaml;

namespace WhyFi;

public partial class App : Application
{
    Window? _window;

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, e) => SelfTest.Log($"Unhandled: {e.Exception}");
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        if (Environment.GetCommandLineArgs().Contains("--self-test"))
        {
            _window = SelfTest.Run();
            return;
        }
        _window = new MainWindow();
        _window.Activate();
    }
}
