using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace WhyFi;

public static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        WinRT.ComWrappersSupport.InitializeComWrappers();
        Application.Start(_p =>
        {
            SynchronizationContext.SetSynchronizationContext(
                new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
            _ = new App(args);
        });
        return App.ExitCode;
    }
}

public sealed class App : Application
{
    public static int ExitCode { get; set; }

    readonly string[] _args;
    Window? _window;

    public App(string[] args)
    {
        _args = args;
        UnhandledException += (_, e) => SelfTest.Log($"Unhandled: {e.Exception}");
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        Resources.MergedDictionaries.Add(new XamlControlsResources());
        if (_args.Contains("--self-test"))
        {
            _window = SelfTest.Run();
            return;
        }
        _window = new MainWindow();
        _window.Activate();
    }
}
