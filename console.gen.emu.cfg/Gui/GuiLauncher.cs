using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Themes.Fluent;
using System.Runtime.InteropServices;

namespace console.gen.emu.cfg;

public static class GuiLauncher
{
  public static void Run()
  {
    if (OperatingSystem.IsWindows())
    {
      HideOwnConsoleWindow();
    }

    // Avalonia needs an STA thread on Windows (clipboard, drag & drop), the async Main isn't one
    var guiThread = new Thread(() =>
      AppBuilder.Configure<GuiApp>()
        .UsePlatformDetect()
        .StartWithClassicDesktopLifetime([])
    );
    if (OperatingSystem.IsWindows())
    {
      guiThread.SetApartmentState(ApartmentState.STA);
    }
    guiThread.Start();
    guiThread.Join();
  }

  // a double click opens a console window just for us, close it. Started from a terminal the console is shared, keep it
  static void HideOwnConsoleWindow()
  {
    var processes = new uint[2];
    if (GetConsoleProcessList(processes, (uint)processes.Length) == 1)
    {
      FreeConsole();
    }
  }

  [DllImport("kernel32.dll")]
  static extern uint GetConsoleProcessList(uint[] processList, uint processCount);

  [DllImport("kernel32.dll")]
  static extern bool FreeConsole();
}

public class GuiApp : Application
{
  public override void Initialize()
  {
    Styles.Add(new FluentTheme());
  }

  public override void OnFrameworkInitializationCompleted()
  {
    if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
    {
      desktop.MainWindow = new MainWindow();
    }
    base.OnFrameworkInitializationCompleted();
  }
}
