using Velopack;

namespace MRF.Weighment.Desktop;

public static class Program
{
    [STAThread]
    public static void Main()
    {
        // Must run first: when the installer or updater starts the app with a hook argument,
        // Velopack handles it and exits here, before any window or database is opened.
        VelopackApp.Build().Run();

        var app = new App();
        app.InitializeComponent();
        app.Run();
    }
}
