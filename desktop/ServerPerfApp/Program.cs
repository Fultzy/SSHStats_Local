using System;
using System.Threading;
using System.Windows;

namespace ServerPerf
{
    static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            bool created;
            using (var mutex = new Mutex(true, "ServerPerfApp-single-instance", out created))
            {
                if (!created)
                {
                    // Already running: ask the running copy to show itself.
                    try { using (var ev = EventWaitHandle.OpenExisting("ServerPerfApp-show")) ev.Set(); } catch (Exception) { }
                    return;
                }
                var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                try
                {
                    // Dark styles for buttons, scrollbars and tooltips.
                    app.Resources.MergedDictionaries.Add(new ResourceDictionary
                    {
                        Source = new Uri("/ServerPerfApp;component/Theme.xaml", UriKind.Relative)
                    });
                }
                catch (Exception) { }
                bool minimized = Array.Exists(args, a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));
                new MainWindow(minimized);
                app.Run();
                GC.KeepAlive(mutex);
            }
        }
    }
}
