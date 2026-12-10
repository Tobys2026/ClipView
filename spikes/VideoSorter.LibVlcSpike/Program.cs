using System;
using System.IO;
using Microsoft.UI.Xaml;

namespace VideoSorter.LibVlcSpike;

/// <summary>
/// Custom entry point for unpackaged LibVLC spike executable. Spec §8 step 0.
/// </summary>
public static class Program
{
    /// <summary>
    /// Application entry point. Spec §8 step 0.
    /// </summary>
    /// <param name="args">Command line arguments.</param>
    [STAThread]
    public static void Main(string[] args)
    {
        try
        {
            WinRT.ComWrappersSupport.InitializeComWrappers();
            Application.Start((p) =>
            {
                var context = new Microsoft.UI.Dispatching.DispatcherQueueSynchronizationContext(Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread());
                System.Threading.SynchronizationContext.SetSynchronizationContext(context);
                new App();
            });
        }
        catch (Exception ex)
        {
            File.WriteAllText(System.IO.Path.Combine(AppContext.BaseDirectory, "spike_error.txt"), $"Program.Main Exception: {ex}\n{ex.StackTrace}");
        }
    }
}
