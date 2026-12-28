using GeminiDesktop.Host;
using GeminiDesktop.Mcp;
using GeminiDesktop.Models;
using GeminiDesktop.Native;
using Wpf = System.Windows;

namespace GeminiDesktop;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        bool mcpMode = args.Any(a => a.Equals("--mcp", StringComparison.OrdinalIgnoreCase));
        if (mcpMode)
        {
            return McpStdioServer.RunAsync().GetAwaiter().GetResult();
        }

        bool startInTray = args.Any(a => a.Equals("--tray", StringComparison.OrdinalIgnoreCase));

        using var mutex = new Mutex(initiallyOwned: true, name: @"Local\GeminiDesktopHost.SingleInstance.v1", out bool createdNew);
        if (!createdNew)
        {
            // Another GUI host instance is already running: ask it to open its Control Panel unless --tray
            if (!startInTray)
            {
                _ = NamedPipeServer.SendOnceAsync(new IpcRequest { Command = "show_panel" }, 1500)
                    .GetAwaiter().GetResult();
            }
            return 0;
        }

        AppDomain.CurrentDomain.ProcessExit += (_, _) => NativeCursorManager.RestoreSystemCursors();
        AppDomain.CurrentDomain.UnhandledException += (_, _) => NativeCursorManager.RestoreSystemCursors();

        var app = new Wpf.Application
        {
            ShutdownMode = Wpf.ShutdownMode.OnExplicitShutdown
        };

        try
        {
            using var host = new TrayHostApp(startMinimizedToTray: startInTray);
            return app.Run();
        }
        finally
        {
            NativeCursorManager.RestoreSystemCursors();
        }
    }
}
