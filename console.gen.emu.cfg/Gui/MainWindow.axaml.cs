using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using common.utils;
using gen.emu.cfg.SteamNetwork;
using QRCoder;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace console.gen.emu.cfg;

// The GUI only builds a command line and runs this same exe as a child process,
// so a run behaves exactly like the console tool and every run starts with a fresh state.
public partial class MainWindow : Window
{
  readonly string baseFolder = Utils.GetExeDir();
  Process? running;
  bool cancelled;
  List<uint> runningAppIds = [];

  public MainWindow()
  {
    InitializeComponent();

    StartButton.Click += async (_, _) => await StartAsync();
    CancelButton.Click += (_, _) => KillRunning();
    LogoutButton.Click += async (_, _) => await LogoutAsync();
    AnonCheck.IsCheckedChanged += (_, _) => UpdateLoginControls();
    Closing += (_, _) => KillRunning();

    LoadAccounts();
    UpdateLoginControls();
  }

  void UpdateLoginControls()
  {
    bool anon = AnonCheck.IsChecked == true;
    AccountBox.IsEnabled = !anon;
    PasswordBox.IsEnabled = !anon;
    QrCheck.IsEnabled = !anon;
  }

  // one folder per stored account, see Auth
  void LoadAccounts()
  {
    var credsDir = Path.Combine(baseFolder, "credentials");
    AccountBox.ItemsSource = Directory.Exists(credsDir)
      ? Directory.GetDirectories(credsDir).Select(Path.GetFileName).Order().ToList()
      : [];
  }

  List<uint>? ParseAppIds()
  {
    var parts = (AppIdsBox.Text ?? "").Split([' ', ',', ';', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
    var ids = new List<uint>();
    foreach (var part in parts)
    {
      if (!uint.TryParse(part, CultureInfo.InvariantCulture, out var id) || id == 0)
      {
        StatusText.Text = $"'{part}' is not a valid AppID";
        return null;
      }
      ids.Add(id);
    }
    if (ids.Count == 0)
    {
      StatusText.Text = "Enter at least one AppID";
      return null;
    }
    return ids;
  }

  List<string> BuildArgs(IEnumerable<uint> appIds)
  {
    List<string> args = [.. appIds.Select(id => id.ToString(CultureInfo.InvariantCulture)), "--nologcolor", "--codes-from-stdin"];

    if (AnonCheck.IsChecked == true)
    {
      args.Add("--anon");
    }
    else
    {
      var account = AccountBox.Text?.Trim();
      if (!string.IsNullOrEmpty(account))
      {
        args.AddRange(["-u", account]);
      }
      if (QrCheck.IsChecked == true)
      {
        args.Add("--qr");
      }
    }

    (CheckBox Box, string Arg)[] flags = [
      (IconsCheck, "--icons"), (ImagesCheck, "--imgs"), (ScreenshotsCheck, "--scrn"), (ThumbsCheck, "--thumbs"),
      (VideoCheck, "--vid"), (InvIconsCheck, "--invicons"), (InvIconsLargeCheck, "--inviconslarge"),
      (NoNetCheck, "--nonet"), (NoCloudDirsCheck, "--noclouddirs"), (FromBackupCheck, "--frombackup"),
      (OfflineCheck, "--offline"), (VerboseCheck, "-v"),
    ];
    args.AddRange(flags.Where(f => f.Box.IsChecked == true).Select(f => f.Arg));
    return args;
  }

  ProcessStartInfo NewToolProcess(IEnumerable<string> args)
  {
    var psi = new ProcessStartInfo(Environment.ProcessPath ?? throw new InvalidOperationException("Unknown exe path"))
    {
      UseShellExecute = false,
      CreateNoWindow = true,
      RedirectStandardInput = true,
      RedirectStandardOutput = true,
      RedirectStandardError = true,
      StandardOutputEncoding = Encoding.UTF8,
      StandardErrorEncoding = Encoding.UTF8,
      WorkingDirectory = baseFolder,
    };
    foreach (var arg in args)
    {
      psi.ArgumentList.Add(arg);
    }
    return psi;
  }

  async Task StartAsync()
  {
    var appIds = ParseAppIds();
    if (appIds is null || running is not null)
    {
      return;
    }

    var psi = NewToolProcess(BuildArgs(appIds));
    var password = PasswordBox.Text;
    if (AnonCheck.IsChecked != true && !string.IsNullOrEmpty(password))
    {
      // not on the command line, other programs can read that
      psi.Environment[Auth.PASSWORD_ENV_VAR] = password;
    }

    LogBox.Text = "";
    ResultsPanel.Children.Clear();
    HideQr();
    runningAppIds = appIds;
    cancelled = false;
    SetRunning(true, "Running...");
    bool succeeded = false;

    try
    {
      var process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start the tool");
      running = process;
      process.OutputDataReceived += (_, e) => { if (e.Data is not null) Dispatcher.UIThread.Post(() => HandleLine(e.Data)); };
      process.ErrorDataReceived += (_, e) => { if (e.Data is not null) Dispatcher.UIThread.Post(() => AppendLog(e.Data)); };
      process.BeginOutputReadLine();
      process.BeginErrorReadLine();

      await process.WaitForExitAsync();
      // let the last queued output lines arrive first
      await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
      succeeded = !cancelled && process.ExitCode == 0;
      SetRunning(false, cancelled ? "Cancelled" : process.ExitCode == 0 ? "Done" : $"Failed (exit code {process.ExitCode}), see the log");
    }
    catch (Exception ex)
    {
      AppendLog(ex.Message);
      SetRunning(false, "Failed to start");
    }
    finally
    {
      running?.Dispose();
      running = null;
      HideQr();
      // a successful login creates or updates an account folder
      LoadAccounts();
      if (succeeded)
      {
        ShowResults();
      }
    }
  }

  void SetRunning(bool isRunning, string status)
  {
    StartButton.IsEnabled = !isRunning;
    LogoutButton.IsEnabled = !isRunning;
    CancelButton.IsEnabled = isRunning;
    StatusText.Text = status;
  }

  void KillRunning()
  {
    try
    {
      cancelled = running is not null;
      running?.Kill(entireProcessTree: true);
    }
    catch (InvalidOperationException)
    {
      // already exited
    }
  }

  void HandleLine(string line)
  {
    if (line.StartsWith(Auth.QR_LINK_PREFIX, StringComparison.Ordinal))
    {
      ShowQr(line.Substring(Auth.QR_LINK_PREFIX.Length).Trim());
      return;
    }
    if (line.Contains('█'))
    {
      return; // the console version of the QR code, the image is shown instead
    }
    if (line.StartsWith(Auth.CODE_PROMPT_PREFIX, StringComparison.Ordinal))
    {
      _ = AskForCodeAsync(line.Substring(Auth.CODE_PROMPT_PREFIX.Length));
      return;
    }
    if (line.EndsWith("Connected!", StringComparison.Ordinal))
    {
      HideQr();
    }
    AppendLog(line);
  }

  void AppendLog(string line)
  {
    LogBox.Text += line + Environment.NewLine;
    LogBox.CaretIndex = LogBox.Text.Length;
  }

  void ShowQr(string url)
  {
    using var qrGenerator = new QRCodeGenerator();
    using var qrData = qrGenerator.CreateQrCode(url, QRCodeGenerator.ECCLevel.L);
    var png = new PngByteQRCode(qrData).GetGraphic(8);
    QrImage.Source = new Bitmap(new MemoryStream(png));
    QrText.Text = QrPanel.IsVisible
      ? "Steam refreshed the QR code, the previous one no longer works. Already scanned it? Then just confirm in the app."
      : "Scan this QR code with the Steam mobile app to log in.";
    QrPanel.IsVisible = true;
  }

  void HideQr()
  {
    QrPanel.IsVisible = false;
    QrImage.Source = null;
  }

  async Task AskForCodeAsync(string prompt)
  {
    bool retry = prompt.EndsWith(Auth.CODE_PROMPT_RETRY_SUFFIX, StringComparison.Ordinal);
    var kind = retry ? prompt.Substring(0, prompt.Length - Auth.CODE_PROMPT_RETRY_SUFFIX.Length) : prompt;
    var question = kind.StartsWith(Auth.CODE_KIND_EMAIL, StringComparison.Ordinal)
      ? $"Enter the Steam Guard code sent by email to {kind.Substring(Auth.CODE_KIND_EMAIL.Length).TrimStart(':')}"
      : "Enter the Steam Guard code from the Steam mobile app";
    if (retry)
    {
      question = "The previous code was wrong. " + question;
    }

    var code = await CodeDialog.AskAsync(this, question);
    var process = running;
    if (process is null)
    {
      return;
    }
    // an empty line makes the tool stop the login with a clear error
    await process.StandardInput.WriteLineAsync(code ?? "");
    await process.StandardInput.FlushAsync();
  }

  // the generated steam_settings folder of each app of the last run
  void ShowResults()
  {
    var generatedDir = Path.Combine(baseFolder, "generated");
    if (!Directory.Exists(generatedDir))
    {
      return;
    }

    foreach (var appId in runningAppIds)
    {
      var appDir = Directory.GetDirectories(generatedDir, $"*-{appId}")
        .Select(d => new DirectoryInfo(d))
        .OrderByDescending(d => d.LastWriteTimeUtc)
        .FirstOrDefault();
      var settingsDir = appDir is null ? null : new DirectoryInfo(Path.Combine(appDir.FullName, "gse", "steam_settings"));
      if (settingsDir is null || !settingsDir.Exists)
      {
        continue;
      }

      // a TextBlock, a plain string would turn the "_" into an access key and hide it
      var button = new Button { Content = new TextBlock { Text = $"Open steam_settings of {appDir!.Name}" } };
      button.Click += async (_, _) => await Launcher.LaunchDirectoryInfoAsync(settingsDir);
      ResultsPanel.Children.Add(button);
    }
  }

  async Task LogoutAsync()
  {
    var account = AccountBox.Text?.Trim();
    List<string> args = ["--logout", "--nologcolor"];
    if (!string.IsNullOrEmpty(account))
    {
      args.AddRange(["-u", account]);
    }

    LogBox.Text = "";
    try
    {
      using var process = Process.Start(NewToolProcess(args)) ?? throw new InvalidOperationException("Failed to start the tool");
      process.StandardInput.Close();
      var output = await process.StandardOutput.ReadToEndAsync();
      await process.WaitForExitAsync();
      AppendLog(output.TrimEnd());
      StatusText.Text = string.IsNullOrEmpty(account) ? "Logged out the last used account" : $"Logged out '{account}'";
    }
    catch (Exception ex)
    {
      AppendLog(ex.Message);
    }
    AccountBox.Text = "";
    LoadAccounts();
  }
}

// a small modal dialog asking for one line of text
static class CodeDialog
{
  public static Task<string?> AskAsync(Window owner, string question)
  {
    var input = new TextBox { PlaceholderText = "code", Width = 200 };
    var ok = new Button { Content = "OK", IsDefault = true };
    var cancel = new Button { Content = "Cancel", IsCancel = true };
    var dialog = new Window
    {
      Title = "Steam Guard",
      SizeToContent = SizeToContent.WidthAndHeight,
      CanResize = false,
      WindowStartupLocation = WindowStartupLocation.CenterOwner,
      Content = new StackPanel
      {
        Margin = new(16),
        Spacing = 10,
        Children =
        {
          new TextBlock { Text = question, MaxWidth = 360, TextWrapping = Avalonia.Media.TextWrapping.Wrap },
          input,
          new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { ok, cancel } },
        },
      },
    };
    ok.Click += (_, _) => dialog.Close(input.Text);
    cancel.Click += (_, _) => dialog.Close(null);
    dialog.Opened += (_, _) => input.Focus();
    return dialog.ShowDialog<string?>(owner);
  }
}
