using SteamKit2;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using System.Text.Json;
using SteamKit2.Authentication;
using System.Globalization;
using common.utils;
using QRCoder;

namespace gen.emu.cfg.SteamNetwork;

public class Auth
{
  private static Auth? _instance;
  public static Auth Instance => _instance ??= new Auth();

  const string CRED_FILENAME_GUARD_DATA = "guard";
  const string CRED_FILENAME_REFRESH_TOKEN = "refresh_tk";
  const string CRED_FILENAME_ACCOUNT_NAME = "acname";
  const string CRED_FILENAME_LAST_ACCOUNT = "last_account";

  // files protected with the Windows Data Protection API (DPAPI), bound to the current Windows user
  const string DPAPI_PREFIX = "dpapi:";

  // only used for the old files and on non-Windows systems, where DPAPI isn't available
  const string SALT = "9enFFFe40FFFcf9"; // gen.emu.cfg
  const string CRED_FILE_PASSWORD =
    @"g9qg6DEamBB8zzjMSnDSeUQcd6599hLwv0rEDtJGRDo53fhoDLW0EVKFvTWXkfXQ9aMqOwLCDNBN3qhT3mGAsBOapnUxU6XioYiaL";

  const string CREDS_FOLDER_NAME = @"credentials";

  // when this is true, the Steam Guard JWT and the refresh token/JWT (which are stored for later logins) will expire in ~7 months
  // Steam Guard JWT is used in later logins to avoid triggering the email/2FA again
  // refresh token/JWT is used in later logins as a substitute for the password, so the user doesn't have re-enter it again
  const bool PERSISTENT_LOGIN = true;
  const int MAX_LOGIN_ATTEMPTS = 3;

  string creds_base_dir = CREDS_FOLDER_NAME;

  readonly TimeSpan MaxReconnectDelay = TimeSpan.FromSeconds(10);

  TaskCompletionSource<SteamUser.LoggedOnCallback> activeLogin = new();
  TaskCompletionSource activeDisconnect = new();
  
  bool isRunning;
  bool attemptingConnection;
  TimeSpan reconnectDelay;
  int loginAttempts;

  SteamUser steamUser = default!;

  string? username;
  string? password;
  bool anonUser;
  bool qrLogin;

  string? storedRefreshToken;
  string? storedAccountName;
  string? storedGuardData;
  bool loggingInWithStoredToken;

  // results meaning the token itself is no good, not a temporary problem
  static readonly HashSet<EResult> rejectedTokenResults = [
    EResult.InvalidPassword,
    EResult.AccessDenied,
    EResult.Expired,
    EResult.Revoked,
    EResult.InvalidSignature,
  ];


  public SteamUser GetSteamUser => isRunning ? steamUser : throw new InvalidOperationException("Not logged in");

  // set by --codes-from-stdin, used when another program (the GUI) runs the tool
  public bool ReadCodesFromStdin { get; set; }

  // the lines a calling program looks for on stdout
  public const string QR_LINK_PREFIX = "QR code link: ";
  public const string CODE_PROMPT_PREFIX = "[gen.emu] Steam Guard code needed: ";
  public const string CODE_PROMPT_RETRY_SUFFIX = " (previous code was wrong)";
  public const string CODE_KIND_DEVICE = "app";
  public const string CODE_KIND_EMAIL = "email";
  // name of the env var a calling program can pass the password in, so it doesn't show up in the process list
  public const string PASSWORD_ENV_VAR = "GEN_EMU_PASSWORD";


  public void Init(string baseFolder)
  {
    if (isRunning)
    {
      return;
    }

    creds_base_dir = Path.Combine(baseFolder, CREDS_FOLDER_NAME);
    MigrateLegacyCreds();
  }

  // the account given by the user, otherwise the last one that logged in successfully
  void LoadAccountCreds(string? requestedAccount)
  {
    storedRefreshToken = null;
    storedAccountName = null;
    storedGuardData = null;

    var account = string.IsNullOrWhiteSpace(requestedAccount)
      ? TryReadCredFile(creds_base_dir, CRED_FILENAME_LAST_ACCOUNT)
      : requestedAccount;
    if (string.IsNullOrWhiteSpace(account))
    {
      return;
    }

    var accountDir = GetAccountDir(account);
    storedRefreshToken = TryReadCredFile(accountDir, CRED_FILENAME_REFRESH_TOKEN);
    storedAccountName = TryReadCredFile(accountDir, CRED_FILENAME_ACCOUNT_NAME);
    storedGuardData = TryReadCredFile(accountDir, CRED_FILENAME_GUARD_DATA);
    if (string.IsNullOrEmpty(storedRefreshToken))
    {
      // a token without its account (or the other way around) can't be used
      storedAccountName = null;
    }
  }

  // deletes the stored login data of the given account, or of the last one if none is given
  public bool Logout(string? account)
  {
    var lastAccount = TryReadCredFile(creds_base_dir, CRED_FILENAME_LAST_ACCOUNT);
    account = string.IsNullOrWhiteSpace(account) ? lastAccount : account;
    if (string.IsNullOrWhiteSpace(account))
    {
      return false;
    }

    bool deleted = false;
    var accountDir = GetAccountDir(account);
    if (Directory.Exists(accountDir))
    {
      Directory.Delete(accountDir, true);
      deleted = true;
    }

    if (!string.IsNullOrEmpty(lastAccount) && GetAccountKey(lastAccount) == GetAccountKey(account))
    {
      File.Delete(Path.Combine(creds_base_dir, CRED_FILENAME_LAST_ACCOUNT));
      deleted = true;
    }

    return deleted;
  }

  // Steam account names are case insensitive
  static string GetAccountKey(string account) => Utils.SanitizeFilename(account.Trim().ToLowerInvariant());

  string GetAccountDir(string account) => Path.Combine(creds_base_dir, GetAccountKey(account));

  // older versions stored a single account directly in the creds folder, encrypted with a key from the source code
  void MigrateLegacyCreds()
  {
    string[] legacyFiles = [CRED_FILENAME_REFRESH_TOKEN, CRED_FILENAME_ACCOUNT_NAME, CRED_FILENAME_GUARD_DATA];
    if (!legacyFiles.Any(f => File.Exists(Path.Combine(creds_base_dir, f))))
    {
      return;
    }

    var account = TryReadCredFile(creds_base_dir, CRED_FILENAME_ACCOUNT_NAME);
    if (!string.IsNullOrWhiteSpace(account))
    {
      var accountDir = GetAccountDir(account);
      bool migrated = true;
      foreach (var filename in legacyFiles)
      {
        var data = TryReadCredFile(creds_base_dir, filename);
        migrated &= data is null || TryWriteCredFile(accountDir, filename, data);
      }
      migrated &= TryWriteCredFile(creds_base_dir, CRED_FILENAME_LAST_ACCOUNT, account);
      if (!migrated)
      {
        return; // keep the old files, try again next time
      }
    }

    // without an account name the old data is useless, remove it either way
    foreach (var filename in legacyFiles)
    {
      File.Delete(Path.Combine(creds_base_dir, filename));
    }
  }

  public async Task<SteamUser.LoggedOnCallback> LoginAsync(string? username, string? password, bool anon = false, bool qr = false)
  {
    if (isRunning)
    {
      return await activeLogin.Task.ConfigureAwait(false);
    }

    ResetState();

    isRunning = true;
    attemptingConnection = true;

    this.username = username;
    this.password = password;
    anonUser = anon;
    qrLogin = qr;
    if (!anon)
    {
      LoadAccountCreds(username);
    }

    // get the steamuser handler, which is used for logging on after successfully connecting
    steamUser = Client.Instance.GetSteamClient.GetHandler<SteamUser>() ?? throw new NullReferenceException("Couldn't get SteamUser instance");

    // create our callback handling loop
    _ = Task.Run(() =>
    {
      while (isRunning)
      {
        // in order for the callbacks to get routed, they need to be handled by the manager
        Client.Instance.GetCallbackManager.RunWaitCallbacks(TimeSpan.FromSeconds(1));
      }
    });

    await Task.Yield();

    // register a few callbacks we're interested in
    // these are registered upon creation to a callback manager, which will then route the callbacks
    // to the functions specified
    Client.Instance.GetCallbackManager.Subscribe<SteamClient.ConnectedCallback>(OnConnected);
    Client.Instance.GetCallbackManager.Subscribe<SteamClient.DisconnectedCallback>(OnDisconnected);

    Client.Instance.GetCallbackManager.Subscribe<SteamUser.LoggedOnCallback>(OnLoggedOn);
    Client.Instance.GetCallbackManager.Subscribe<SteamUser.LoggedOffCallback>(OnLoggedOff);

    // initiate the connection
    Client.Instance.GetSteamClient.Connect();

    return await activeLogin.Task.ConfigureAwait(false);
  }

  public Task ShutdownAsync()
  {
    if (!isRunning)
    {
      return Task.CompletedTask;
    }

    attemptingConnection = false;
    loginAttempts = MAX_LOGIN_ATTEMPTS;
    steamUser?.LogOff();
    Client.Instance.GetSteamClient.Disconnect();
    return activeDisconnect.Task;
  }


  void ResetState()
  {
    activeLogin = new();
    activeDisconnect = new();

    isRunning = false;
    attemptingConnection = false;

    // connection to steam takes a consistent amount of **trials** not seconds!
    // around 4-6 times, it won't matter if we started with a big delay or a small delay
    // in either cases we have to try 4-6 times
    reconnectDelay = TimeSpan.FromMilliseconds(10);

    loginAttempts = 0;

    steamUser = null!;

    username = null;
    password = null;
    anonUser = false;
    qrLogin = false;
  }


  string EncryptString(string inputString, string password)
  {
    // generate a Key and initialization vector from the password
    using var aes = Aes.Create();
    // key size of 256 bits
    aes.KeySize = 256;
    aes.BlockSize = 128;
    aes.Key = Rfc2898DeriveBytes.Pbkdf2(
      password,
      Encoding.UTF8.GetBytes(SALT),
      10000, // iterations count
      HashAlgorithmName.SHA512,
      aes.KeySize / 8
    );
    aes.IV = Rfc2898DeriveBytes.Pbkdf2(
      password,
      Encoding.UTF8.GetBytes(SALT),
      10000, // iterations count
      HashAlgorithmName.SHA512,
      aes.BlockSize / 8
    );

    using var memoryStream = new MemoryStream();
    // write the initialization vector
    memoryStream.Write(aes.IV, 0, aes.IV.Length);

    using var cryptoStream = new CryptoStream(memoryStream, aes.CreateEncryptor(), CryptoStreamMode.Write);
    var strBytes = Encoding.UTF8.GetBytes(inputString);
    var compressedData = Utils.CompressData(strBytes);

    // write the compressed data length first so we know how to read back
    var lengthPrefix = BitConverter.GetBytes(compressedData.Length);
    cryptoStream.Write(lengthPrefix, 0, lengthPrefix.Length);
    // write the compressed data
    cryptoStream.Write(compressedData, 0, compressedData.Length);
    // finalize encryption
    cryptoStream.FlushFinalBlock();

    return Convert.ToBase64String(memoryStream.ToArray());
  }

  string DecryptString(string encryptedCompressedDataBase64, string password)
  {
    // generate a Key and initialization vector from the password
    using var aes = Aes.Create();
    // key size of 256 bits
    aes.KeySize = 256;
    aes.BlockSize = 128;
    aes.Key = Rfc2898DeriveBytes.Pbkdf2(
      password,
      Encoding.UTF8.GetBytes(SALT),
      10000, // iterations count
      HashAlgorithmName.SHA512,
      aes.KeySize / 8
    );

    var encryptedCompressedData = Convert.FromBase64String(encryptedCompressedDataBase64);
    using var memoryStream = new MemoryStream(encryptedCompressedData);
    // read the IV first
    byte[] iv = new byte[aes.BlockSize / 8];
    for (int idx = 0; idx < iv.Length;)
    {
      var bytesRead = memoryStream.Read(iv, idx, iv.Length - idx);
      if (bytesRead == 0)
      {
        throw new InvalidOperationException($"Invalid IV length: expected={iv.Length}, read={idx}");
      }
      idx += bytesRead;
    }
    aes.IV = iv;

    using var cryptoStream = new CryptoStream(memoryStream, aes.CreateDecryptor(), CryptoStreamMode.Read);

    // read length of compressed data
    byte[] lengthPrefix = new byte[sizeof(int)];
    for (int idx = 0; idx < lengthPrefix.Length;)
    {
      var bytesRead = cryptoStream.Read(lengthPrefix, idx, lengthPrefix.Length - idx);
      if (bytesRead == 0)
      {
        throw new InvalidOperationException($"Invalid data length prefix: expected={lengthPrefix.Length}, read={idx}");
      }
      idx += bytesRead;
    }
    int compressedDataLength = BitConverter.ToInt32(lengthPrefix, 0);

    // read compressed data
    byte[] compressedData = new byte[compressedDataLength];
    for (int idx = 0; idx < compressedData.Length;)
    {
      var bytesRead = cryptoStream.Read(compressedData, idx, compressedData.Length - idx);
      if (bytesRead == 0)
      {
        throw new InvalidOperationException($"Invalid data length: expected={compressedData.Length}, read={idx}");
      }
      idx += bytesRead;
    }

    var data = Utils.DecompressData(compressedData);
    return Encoding.UTF8.GetString(data);
  }

  string? TryReadCredFile(string dir, string filename)
  {
    try
    {
      var credFilepath = Path.Combine(dir, filename);
      if (!File.Exists(credFilepath))
      {
        return null;
      }

      var content = File.ReadAllText(credFilepath);
      if (content.StartsWith(DPAPI_PREFIX, StringComparison.Ordinal))
      {
        if (!OperatingSystem.IsWindows())
        {
          return null;
        }
        var data = ProtectedData.Unprotect(
          Convert.FromBase64String(content.Substring(DPAPI_PREFIX.Length)),
          Encoding.UTF8.GetBytes(filename),
          DataProtectionScope.CurrentUser
        );
        return Encoding.UTF8.GetString(data);
      }

      return DecryptString(content, $"{CRED_FILE_PASSWORD}/{filename}");
    }
    catch
    {
      return null;
    }
  }

  bool TryWriteCredFile(string dir, string filename, string? data)
  {
    if (string.IsNullOrEmpty(data))
    {
      return false;
    }

    try
    {
      Directory.CreateDirectory(dir);
      var credFilepath = Path.Combine(dir, filename);
      string content;
      if (OperatingSystem.IsWindows())
      {
        var protectedData = ProtectedData.Protect(
          Encoding.UTF8.GetBytes(data),
          Encoding.UTF8.GetBytes(filename), // entropy, so one file can't be swapped for another
          DataProtectionScope.CurrentUser
        );
        content = DPAPI_PREFIX + Convert.ToBase64String(protectedData);
      }
      else
      {
        content = EncryptString(data, $"{CRED_FILE_PASSWORD}/{filename}");
      }

      File.WriteAllText(credFilepath, content, Utils.Utf8EncodingNoBom);
      if (!OperatingSystem.IsWindows())
      {
        File.SetUnixFileMode(credFilepath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
      }
      return true;
    }
    catch
    {
      return false;
    }
  }

  void TryDeleteCredFile(string dir, string filename)
  {
    try
    {
      File.Delete(Path.Combine(dir, filename));
    }
    catch
    {

    }
  }



  async Task<AuthPollResult?> AttemptCleanLogin(string? guardData)
  {
    // the console authenticator blocks on stdin for Steam Guard codes, which never comes without a console
    IAuthenticator authenticator =
      ReadCodesFromStdin ? new StdinAuthenticator()
      : Console.IsInputRedirected ? new NonInteractiveAuthenticator()
      : new UserConsoleAuthenticator();

    if (qrLogin)
    {
      var qrSession = await Client.Instance.GetSteamClient.Authentication.BeginAuthSessionViaQRAsync(new AuthSessionDetails
      {
        IsPersistentSession = PERSISTENT_LOGIN,
        Authenticator = authenticator,
      }).ConfigureAwait(false);

      // Steam refreshes the challenge from time to time, the old code stops working then.
      // SteamKit doesn't tell whether the code was already scanned, so say what the new one is for
      qrSession.ChallengeURLChanged = () => PrintQrCode(qrSession.ChallengeURL, refreshed: true);
      PrintQrCode(qrSession.ChallengeURL, refreshed: false);

      return await qrSession.PollingWaitForResultAsync().ConfigureAwait(false);
    }

    if (string.IsNullOrEmpty(username) || string.IsNullOrEmpty(password))
    {
      throw new InvalidOperationException("No stored login for this account, login with -u <name> -p <password>, or with --qr using the Steam mobile app");
    }

    // Begin authenticating via credentials
    var authSession = await Client.Instance.GetSteamClient.Authentication.BeginAuthSessionViaCredentialsAsync(new AuthSessionDetails
    {
      Username = username,
      Password = password,
      IsPersistentSession = PERSISTENT_LOGIN,

      // See NewGuardData comment below
      GuardData = guardData,

      Authenticator = authenticator,
    }).ConfigureAwait(false);

    // Starting polling Steam for authentication response
    var pollResponse = await authSession.PollingWaitForResultAsync().ConfigureAwait(false);
    return pollResponse;
  }

  static void PrintQrCode(string url, bool refreshed)
  {
    using var qrGenerator = new QRCodeGenerator();
    using var qrCodeData = qrGenerator.CreateQrCode(url, QRCodeGenerator.ECCLevel.L);
    using var qrCode = new AsciiQRCode(qrCodeData);
    // the block characters get garbled with the default code page when the output is redirected
    Console.OutputEncoding = Encoding.UTF8;
    Console.WriteLine();
    Console.WriteLine(refreshed
      ? "Steam refreshed the QR code, the previous one no longer works. Already scanned it? Then just confirm in the app, nothing else to do:"
      : "Scan this QR code with the Steam mobile app to login:");
    foreach (var line in qrCode.GetLineByLineGraphic(1, drawQuietZones: true))
    {
      Console.WriteLine(line);
    }
    // lets a calling program draw the QR code itself
    Console.WriteLine($"{QR_LINK_PREFIX}{url}");
    Console.WriteLine();
  }

  // for a calling program (the GUI): asks for the code with one marker line on stdout, reads the answer from stdin
  sealed class StdinAuthenticator : IAuthenticator
  {
    static async Task<string> AskAsync(string kind, bool previousCodeWasIncorrect)
    {
      Console.WriteLine($"{CODE_PROMPT_PREFIX}{kind}{(previousCodeWasIncorrect ? CODE_PROMPT_RETRY_SUFFIX : "")}");
      var code = (await Console.In.ReadLineAsync().ConfigureAwait(false))?.Trim();
      return string.IsNullOrEmpty(code)
        ? throw new InvalidOperationException("No Steam Guard code was entered")
        : code;
    }

    public Task<string> GetDeviceCodeAsync(bool previousCodeWasIncorrect) => AskAsync(CODE_KIND_DEVICE, previousCodeWasIncorrect);

    public Task<string> GetEmailCodeAsync(string email, bool previousCodeWasIncorrect) => AskAsync($"{CODE_KIND_EMAIL}:{email}", previousCodeWasIncorrect);

    public Task<bool> AcceptDeviceConfirmationAsync()
    {
      Console.WriteLine("Confirm the login in the Steam mobile app");
      return Task.FromResult(true);
    }
  }

  // used when there is no console to type a Steam Guard code into, a mobile app confirmation still works
  sealed class NonInteractiveAuthenticator : IAuthenticator
  {
    static Task<string> NoConsole() => throw new InvalidOperationException(
      "Steam Guard code needed, but there is no console to type it in. Run the tool in a terminal, or login with --qr"
    );

    public Task<string> GetDeviceCodeAsync(bool previousCodeWasIncorrect) => NoConsole();

    public Task<string> GetEmailCodeAsync(string email, bool previousCodeWasIncorrect) => NoConsole();

    public Task<bool> AcceptDeviceConfirmationAsync()
    {
      Console.WriteLine("Confirm the login in the Steam mobile app");
      return Task.FromResult(true);
    }
  }

  void StoreNewLoginData(AuthPollResult? pollResponse)
  {
    if (pollResponse is null)
    {
      throw new InvalidOperationException("Empty auth response");
    }

    storedAccountName = !string.IsNullOrEmpty(pollResponse.AccountName)
      ? pollResponse.AccountName
      : username;
    if (string.IsNullOrEmpty(storedAccountName))
    {
      return; // nowhere to store it, it's still used for this session
    }

    var accountDir = GetAccountDir(storedAccountName);
    TryWriteCredFile(accountDir, CRED_FILENAME_ACCOUNT_NAME, storedAccountName);

    if (!string.IsNullOrEmpty(pollResponse.NewGuardData))
    {
      // When using certain two factor methods (such as email 2fa), guard data may be provided by Steam
      // for use in future authentication sessions to avoid triggering 2FA again (this works similarly to the old sentry file system).
      // Do note that this guard data is also a JWT token and has an expiration date.
      storedGuardData = pollResponse.NewGuardData;
      TryWriteCredFile(accountDir, CRED_FILENAME_GUARD_DATA, storedGuardData);
    }

    if (!string.IsNullOrEmpty(pollResponse.RefreshToken))
    {
      storedRefreshToken = pollResponse.RefreshToken;
      TryWriteCredFile(accountDir, CRED_FILENAME_REFRESH_TOKEN, storedRefreshToken);
    }
  }



  void OnConnected(SteamClient.ConnectedCallback callback)
  {
    attemptingConnection = false;

    if (anonUser)
    {
      AnonLogin();
    }
    else
    {
      Task.Run(RealLogin);
    }
  }

  void AnonLogin()
  {
    steamUser.LogOnAnonymous(new SteamUser.AnonymousLogOnDetails
    {
      CellID = Client.Instance.GetCellId,
    });
  }

  async Task RealLogin()
  {
    loggingInWithStoredToken = !string.IsNullOrEmpty(storedRefreshToken);
    if (string.IsNullOrEmpty(storedRefreshToken)) // if we don't have a previous refresh token to use for later logins
    {
      try
      {
        var pollResponse = await AttemptCleanLogin(storedGuardData).ConfigureAwait(false);
        StoreNewLoginData(pollResponse);
      }
      catch (Exception e)
      {
        activeLogin.TrySetException(e);
        attemptingConnection = false;
        loginAttempts = MAX_LOGIN_ATTEMPTS;
        Client.Instance.GetSteamClient.Disconnect();
        return;
      }
    }

    if (string.IsNullOrEmpty(storedAccountName))
    {
      if (string.IsNullOrEmpty(username)) // if we also don't have a username
      {
        activeLogin.TrySetException(new InvalidOperationException("Stored username is empty"));
        attemptingConnection = false;
        loginAttempts = MAX_LOGIN_ATTEMPTS;
        Client.Instance.GetSteamClient.Disconnect();
        return;
      }

      storedAccountName = username;
      TryWriteCredFile(GetAccountDir(storedAccountName), CRED_FILENAME_ACCOUNT_NAME, storedAccountName);
    }

    // parse the JWT access token to see the scope and expiration date.
    //ParseJsonWebToken(storedRefreshToken, nameof(storedRefreshToken));
    //ParseJsonWebToken(storedGuardData, nameof(storedGuardData));

    // Logon to Steam with the access token we have received
    // Note that we are using RefreshToken for logging on here
    steamUser.LogOn(new SteamUser.LogOnDetails
    {
      Username = storedAccountName,
      AccessToken = storedRefreshToken,
      ShouldRememberPassword = PERSISTENT_LOGIN, // If you set IsPersistentSession to true, this also must be set to true for it to work correctly
    });
  }

  void OnLoggedOn(SteamUser.LoggedOnCallback callback)
  {
    loginAttempts++;

    if (callback.Result != EResult.OK)
    {
      // Steam rejected the stored token, remove it from disk too, otherwise every later run would try it first again
      if (loggingInWithStoredToken && !string.IsNullOrEmpty(storedAccountName) && rejectedTokenResults.Contains(callback.Result))
      {
        TryDeleteCredFile(GetAccountDir(storedAccountName), CRED_FILENAME_REFRESH_TOKEN);
      }

      if (callback.Result == EResult.TryAnotherCM) // timeout for 2FA/email auth
      {
        activeLogin.TrySetException(new InvalidOperationException($"Unable to login (timeout), result={callback.Result}, extended result={callback.ExtendedResult}"));
        attemptingConnection = false;
        loginAttempts = MAX_LOGIN_ATTEMPTS;
        Client.Instance.GetSteamClient.Disconnect();
      }

      // OnDisconnected callback will be triggered and a clean login attempt will be made
      return;
    }

    // at this point, we'd be able to perform actions on Steam

    // save the current cellid somewhere. if we lose our saved server list, we can use this when retrieving
    // servers from the Steam Directory.
    Client.Instance.TryWriteLastCellId(callback.CellID);

    if (!anonUser && !string.IsNullOrEmpty(storedAccountName))
    {
      // used when no account is given next time
      TryWriteCredFile(creds_base_dir, CRED_FILENAME_LAST_ACCOUNT, storedAccountName);
    }

    activeLogin.TrySetResult(callback);
  }

  void OnLoggedOff(SteamUser.LoggedOffCallback callback)
  {
    //Console.WriteLine($"Logged off: {callback.Result}");
  }

  async void OnDisconnected(SteamClient.DisconnectedCallback callback)
  {
    if (!attemptingConnection)
    {
      if (loginAttempts < MAX_LOGIN_ATTEMPTS)
      {
        // next attempts are done with a clean state in case we have bad credentials from last attempt
        if (!anonUser)
        {
          storedRefreshToken = null;
          storedAccountName = null;
          storedGuardData = null;
        }
        attemptingConnection = true;
        // initiate the connection again
        Client.Instance.GetSteamClient.Connect();
      }
      else // we consumed all available login attempts
      {
        isRunning = false;
        activeDisconnect.TrySetResult();
        activeLogin.TrySetException(new InvalidOperationException($"Disconnected"));
      }

      return;
    }

    // See the note in ResetState(), uncomment this line to check the timing vs attempts
    //Console.WriteLine($"{DateTime.Now} connecting in {reconnectDelay} ...");
    await Task.Delay(reconnectDelay).ConfigureAwait(false);
    reconnectDelay *= 1.5;
    if (reconnectDelay > MaxReconnectDelay)
    {
      reconnectDelay = MaxReconnectDelay;
    }
    Client.Instance.GetSteamClient.Connect();
  }



  // This is simply showing how to parse JWT, this is not required to login to Steam
  void ParseJsonWebToken(string? token, string name)
  {
    if (string.IsNullOrEmpty(token))
    {
      return;
    }

    // You can use a JWT library to do the parsing for you
    var tokenComponents = token.Split('.');

    // Fix up base64url to normal base64
    var base64 = tokenComponents[1].Replace('-', '+').Replace('_', '/');

    if (base64.Length % 4 != 0)
    {
      base64 += new string('=', 4 - base64.Length % 4);
    }

    var payloadBytes = Convert.FromBase64String(base64);

    // Payload can be parsed as JSON, and then fields such expiration date, scope, etc can be accessed
    var payload = JsonDocument.Parse(payloadBytes);

    // For brevity we will simply output formatted json to console
    var formatted = JsonSerializer.Serialize(payload, new JsonSerializerOptions
    {
      WriteIndented = true,
    });
    Console.WriteLine($"{name}: '{token}'");
    Console.WriteLine($"{formatted}");
    Console.WriteLine();
  }


}
