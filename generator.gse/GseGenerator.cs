using CommandLine;
using common.utils;
using common.utils.Logging;
using gen.emu.shared;
using gen.emu.types.Generators;
using gen.emu.types.Models;
using gen.emu.types.Models.StatsAndAchievements;
using gen.emu.types.Models.UserFileSystem;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.Serialization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace generator.gse;


public class GseGenerator : IGenerator
{
  // https://github.com/commandlineparser/commandline
  public class Options
  {
    [Option("nonet", Default = false, Required = false,
      HelpText = "disable networking entirely")]
    public bool DisableNetworking { get; private set; }

    [Option("noclouddirs", Default = false, Required = false,
      HelpText = "disable creating cloud dirs")]
    public bool NoCreateCloudDirs { get; private set; }

  }

  const string ACHIEVEMENT_IMAGE_FOLDER_NAME = "ach_images";
  const string ACHIEVEMENT_IMAGE_LOCKED_FOLDER_NAME = "locked";

  const string DEFAULT_ACH_ICON_RSRC_UNLOCKED = "ach_unlocked_default.jpg";
  const string DEFAULT_ACH_ICON_RSRC_LOCKED = "ach_locked_default.jpg";

  AppInfoModel appInfoModel = default!;

  string baseFolder = string.Empty;

  string extraInfoFolder = string.Empty;

  string settingsFolder = string.Empty;
  string controllerFolder = string.Empty;
  string modsFolder = string.Empty;
  string modsImagesFolder = string.Empty;
  string achievementsImagesFolder = string.Empty;
  string achievementsImagesLockedFolder = string.Empty;

  List<string> supportedLangs = [];

  readonly IniManager iniFiles = new();

  Options options = new();

  public string GenerateVersion()
  {
    using var stwr = new StringWriter();

    var parser = new Parser(settings => settings.HelpWriter = stwr);
    parser.ParseArguments<Options>(["--version"]);

    return stwr.ToString();
  }

  public string GenerateHelpPage()
  {
    using var stwr = new StringWriter();

    var parser = new Parser(settings => settings.HelpWriter = stwr);
    parser.ParseArguments<Options>(["--help"]);

    return stwr.ToString();
  }

  public Task ParseArgs(IEnumerable<string> args)
  {
    var parser = new Parser(settings =>
    {
      settings.IgnoreUnknownArguments = true;
      settings.ParsingCulture = CultureInfo.InvariantCulture;
    });
    parser
      .ParseArguments<Options>(args)
      .WithParsed(opt => options = opt)
      ;
    // TODO
    return Task.CompletedTask;
  }

  public Task Setup(string basepath)
  {
    baseFolder = Path.Combine(basepath, "gse");
    Directory.CreateDirectory(baseFolder);

    extraInfoFolder = Path.Combine(baseFolder, "extra_info");

    settingsFolder = Path.Combine(baseFolder, "steam_settings");
    controllerFolder = Path.Combine(settingsFolder, "controller");
    modsFolder = Path.Combine(settingsFolder, "mods");
    modsImagesFolder = Path.Combine(settingsFolder, "mod_images");
    achievementsImagesFolder = Path.Combine(settingsFolder, ACHIEVEMENT_IMAGE_FOLDER_NAME);
    achievementsImagesLockedFolder = Path.Combine(achievementsImagesFolder, ACHIEVEMENT_IMAGE_LOCKED_FOLDER_NAME);

    return Task.CompletedTask;
  }

  public async Task Generate(AppInfoModel appInfoModel)
  {
    this.appInfoModel = appInfoModel;

    SaveAppid();
    var invTask = SaveAchievements(appInfoModel.StatsAndAchievements.Achievements);
    SaveInventory();
    SaveExtraInfo();
    SaveDepots();
    SaveSupportedLanguages();
    SaveBranches();
    SaveDlcs();
    SaveUfs("Windows", "win");
    SaveUfs("Linux", "linux");
    ParseAndSaveController();
    SaveStats(appInfoModel.StatsAndAchievements.Stats);
    ProcessCmdlineArgs();

    await invTask.ConfigureAwait(false);
    
  }

  private void ProcessCmdlineArgs()
  {
    if (options.DisableNetworking)
    {
      var mainConn = iniFiles.GetSection("configs.main.ini", "main::connectivity");
      mainConn["disable_lan_only"] = ("0", "prevent hooking OS networking APIs and allow any external requests");
      mainConn["disable_networking"] = ("1", "disable all steam networking interface functionality");
      mainConn["disable_sharing_stats_with_gameserver"] = ("1", "prevent sharing stats and achievements with any game server, this also disables the interface ISteamGameServerStats");
      mainConn["disable_source_query"] = ("1", "do not send server details to the server browser, only works for game servers");
      mainConn["share_leaderboards_over_network"] = ("0", "enable sharing leaderboards scores with people playing the same game on the same network");
    }

    if (options.NoCreateCloudDirs)
    {
      var appCloud = iniFiles.GetSection("configs.app.ini", "app::cloud_save::general");
      appCloud["create_default_dir"] = ("0", "should the emu create the default directory for cloud saves on startup '[Steam Install]/userdata/{Steam3AccountID}/{AppID}/'");
      appCloud["create_specific_dirs"] = ("0", "should the emu create the directories specified in the cloud saves section of the current OS on startup");
    }

  }

  public Task Cleanup()
  {
    try
    {
      if (iniFiles.Count > 0)
      {
        Directory.CreateDirectory(settingsFolder);
        iniFiles.WriteAllFiles(settingsFolder);
      }
    }
    finally
    {
      // always reset, otherwise the next app would get this app's ini entries
      ResetState();
    }

    return Task.CompletedTask;
  }

  void ResetState()
  {
    appInfoModel = null!;

    extraInfoFolder = string.Empty;

    settingsFolder = string.Empty;
    controllerFolder = string.Empty;
    modsFolder = string.Empty;
    modsImagesFolder = string.Empty;
    achievementsImagesFolder = string.Empty;
    achievementsImagesLockedFolder = string.Empty;

    supportedLangs.Clear();

    iniFiles.Clear();
  }


  void SaveAppid()
  {
    Directory.CreateDirectory(settingsFolder);
    File.WriteAllText(Path.Combine(settingsFolder, "steam_appid.txt"),
      appInfoModel.AppId.ToString(CultureInfo.InvariantCulture),
    Utils.Utf8EncodingNoBom);
  }

  void SaveExtraInfo()
  {
    bool gotAny =
      appInfoModel.LaunchConfigurations.Count > 0
      || appInfoModel.Product.ProductInfo.Count > 0
      || appInfoModel.Product.AppDetails.Count > 0;
    if (!gotAny)
    {
      return;
    }

    Directory.CreateDirectory(extraInfoFolder);

    static void WriteObj(JsonObject obj, string filepath)
    {
      if (obj.Count == 0)
      {
        return;
      }

      Utils.WriteJson(obj, filepath);
    }

    WriteObj(appInfoModel.LaunchConfigurations, Path.Combine(extraInfoFolder, "launch_config.json"));
    WriteObj(appInfoModel.Product.ProductInfo, Path.Combine(extraInfoFolder, "product_info.json"));
    WriteObj(appInfoModel.Product.AppDetails, Path.Combine(extraInfoFolder, "app_details.json"));
  }

  public void SaveStats(IEnumerable<StatModel> statsModels)
  {
    var stats = statsModels
      .Where(s => s.InternalName.Length > 0)
      .ToList();
    stats.Sort((a, b) => a.Id.CompareTo(b.Id));

    if (stats.Count == 0)
    {
      return;
    }

    static double ClampStatValue(double value, double min, double max)
    {
      if (double.IsNegativeInfinity(value) || value < min)
      {
        return min;
      }
      if (double.IsPositiveInfinity(value) || value > max)
      {
        return max;
      }
      return value;
    }

    var statsList = stats
      .Select(s =>
        new JsonObject
        {
          ["name"] = s.InternalName,
          ["type"] = s.Type.GetEnumAttribute<EnumMemberAttribute, StatType>()?.Value,
          ["default"] = StatType.Int == s.Type
            ? ((int)ClampStatValue(s.DefaultValue, int.MinValue, int.MaxValue)).ToString(CultureInfo.InvariantCulture)
            : ((float)ClampStatValue(s.DefaultValue, float.MinValue, float.MaxValue)).ToString(CultureInfo.InvariantCulture),
          ["global"] = StatType.Int == s.Type // the steam API functions use int64 and double for this prop
            ? ((long)ClampStatValue(s.GlobalTotalValue, long.MinValue, long.MaxValue)).ToString(CultureInfo.InvariantCulture)
            : ((double)ClampStatValue(s.GlobalTotalValue, double.MinValue, double.MaxValue)).ToString(CultureInfo.InvariantCulture),
        }
      )
      .ToList();

    if (statsList.Count != 0)
    {
      Directory.CreateDirectory(settingsFolder);
      Utils.WriteJson(statsList, Path.Combine(settingsFolder, "stats.json"));
    }
  }

  void SaveDepots()
  {
    var depots = appInfoModel.Depots.Depots
      .Where(d => d != 0);

    if (!depots.Any())
    {
      return;
    }

    Directory.CreateDirectory(settingsFolder);
    File.WriteAllLines(Path.Combine(settingsFolder, "depots.txt"), depots.Select(d =>
      d.ToString(CultureInfo.InvariantCulture)
    ), Utils.Utf8EncodingNoBom);

  }

  void SaveSupportedLanguages()
  {
    supportedLangs = [.. appInfoModel.SupportedLanguages];
    if (supportedLangs.Count == 0)
    {
      Log.Instance.Write(Log.Kind.Debug, $"no supported languages found, forcing english as a supported language");
      supportedLangs.Add("english");
    }

    Directory.CreateDirectory(settingsFolder);
    File.WriteAllLines(Path.Combine(settingsFolder, "supported_languages.txt"), supportedLangs, Utils.Utf8EncodingNoBom);
  }

  void SaveBranches()
  {
    const string NAME_PROP = "name";
    const string PUBLIC_BRANCH_NAME = "public";

    var branches = appInfoModel.Branches.Branches
      .Select(br => new JsonObject
        {
          [NAME_PROP] = br.Name,
          ["description"] = br.Description,
          ["protected"] = br.IsProtected,
          ["build_id"] = br.BuildId,
          ["time_updated"] = br.TimeUpdated,
        })
      .ToList();

    // https://partner.steamgames.com/doc/api/ISteamApps#GetBetaInfo
    // "Branch index starting at 0 which is always the default branch."
    var publicBranchIndex = branches.FindIndex(br =>
      // TODO is it ok to ignore case here? "PUBLIC" vs "public"
      string.Equals(PUBLIC_BRANCH_NAME, br[NAME_PROP]?.ToString(), StringComparison.OrdinalIgnoreCase)
    );
    if (branches.Count == 0 || publicBranchIndex < 0)
    {
      Log.Instance.Write(
        Log.Kind.Debug,
        $"no branches found (count={branches.Count}) or missing 'public' branch, adding a dummy 'public' branch"
      );
      branches.Insert(0, new JsonObject
      {
        [NAME_PROP] = PUBLIC_BRANCH_NAME,
        ["description"] = "",
        ["protected"] = false,
        ["build_id"] = 10,
        ["time_updated"] = Utils.GetUnixEpoch(),
      });
    }
    else if (publicBranchIndex > 0)
    {
      Log.Instance.Write(Log.Kind.Debug, $"'public' branch is at index [{publicBranchIndex}], moving it to the top");
      var publicBranch = branches[publicBranchIndex];
      branches.RemoveAt(publicBranchIndex);
      branches.Insert(0, publicBranch);
    }

    Directory.CreateDirectory(settingsFolder);
    Utils.WriteJson(branches, Path.Combine(settingsFolder, "branches.json"));
  }

  void SaveDlcs()
  {
    var dlcs = appInfoModel.Dlcs
      .Where(d => d.Key != 0)
      .Select(d =>
        new KeyValuePair<string, (string, string?)>(
          d.Key.ToString(CultureInfo.InvariantCulture), (d.Value.NameInStore, null)
        )
      );

    var dlcSection = iniFiles.GetSection("configs.app.ini", "app::dlcs");
    dlcSection["unlock_all"] = ("0", "should the emu report all DLCs as unlocked");
    dlcSection.CopyFrom(dlcs);

  }

  void SaveUfs(string platform, string iniSectionSuffix)
  {
    // this is a path normalization/canonicalization function
    // remove trailing '/' 
    // remove trailing "/." (pointing at current dir)
    // remove leading "/." (pointing at current dir)
    // remove any "/." in between
    // and other path sanitization operations
    static string SanitizePath(string path)
    {
      // appid 292930 sets "path=/"
      path = path
        .TrimEnd('/')
        .TrimStart('/');
      // appid 282800 sets "path=save/{64BitSteamID}/."
      while (path.EndsWith("/.", StringComparison.Ordinal))
      {
        path = path.Remove(path.Length - 2);
      }
      while (path.StartsWith("./", StringComparison.Ordinal))
      {
        path = path.Remove(0, 2);
      }

      // remove any "/." in between
      while (true)
      {
        int fidx = path.IndexOf("/./", StringComparison.Ordinal);
        if (fidx < 0)
        {
          break;
        }
        path = path.Remove(fidx, 2);
      }

      if (".".Equals(path, StringComparison.Ordinal))
      {
        return string.Empty;
      }

      return path;
    }

    static string FixupVars(string path)
    {
      return path
        .Replace("{64BitSteamID}", "{::64BitSteamID::}", StringComparison.OrdinalIgnoreCase)
        .Replace("{Steam3AccountID}", "{::Steam3AccountID::}", StringComparison.OrdinalIgnoreCase);
    }

    if (appInfoModel.UserFilesystem.SaveFiles.Count == 0)
    {
      return;
    }

    (List<SaveFileModel> SaveFiles, List<SaveFileOverrideModel> SaveFileOverrides) ufs =
      new(new List<SaveFileModel>(), new List<SaveFileOverrideModel>());

    // add base save files, only the ones matching the target platform
    foreach (var item in appInfoModel.UserFilesystem.SaveFiles)
    {
      if (item.Platforms.Count == 0) // all platforms
      {
        ufs.SaveFiles.Add(item);
      }
      else if (item.Platforms.Any(p => "all".Equals(p, StringComparison.OrdinalIgnoreCase)))
      {
        // appid 130 and appid 50 use "all"
        ufs.SaveFiles.Add(item);
      }
      else if (item.Platforms.Any(p => platform.Equals(p, StringComparison.OrdinalIgnoreCase)))
      {
        ufs.SaveFiles.Add(item);
      }
    }

    // add overrides, only the ones matching the target platform
    foreach (var item in appInfoModel.UserFilesystem.SaveFileOverrides)
    {
      if (platform.Equals(item.Platform, StringComparison.OrdinalIgnoreCase))
      {
        ufs.SaveFileOverrides.Add(item);
      }
    }

    // format the root identifiers like this:
    // {SteamCloudDocuments} >> {::SteamCloudDocuments::}
    // this char ':' is unused on all OSes and mostly used as a separator
    // some games like appid 388880 have broken config,
    // so if any idetifier was not substituted, the emu can
    // then easily detect that by looking for the pattern "::" or "{::"
    // and decide the appropriate action to take

    var paths = new HashSet<string>();
    // overrides only replace the save files whose root they target, the others are kept as they are
    foreach (var saveFile in ufs.SaveFiles)
    {
      var saveFileOverrides = ufs.SaveFileOverrides
        .Where(ov => saveFile.Root.Equals(ov.RootOriginal, StringComparison.OrdinalIgnoreCase))
        .ToList();
      if (saveFileOverrides.Count == 0)
      {
        string newPath = $"{{::{saveFile.Root.Trim()}::}}";
        string pathAfterRoot = SanitizePath(saveFile.PathAfterRoot.Replace("\\", "/", StringComparison.Ordinal));
        if (!string.IsNullOrEmpty(pathAfterRoot))
        {
          newPath += $"/{pathAfterRoot}";
        }

        paths.Add(FixupVars(newPath));
        continue;
      }

      foreach (var ufsOverride in saveFileOverrides)
      {
        // start by "ufs_override.root_new"/"ufs_override.path_after_root_new"
        string overrideBasePath = $"{{::{ufsOverride.RootNew.Trim()}::}}";
        string pathAfterRootNew = SanitizePath(ufsOverride.PathAfterRootNew.Replace("\\", "/", StringComparison.Ordinal));
        if (!string.IsNullOrEmpty(pathAfterRootNew))
        {
          overrideBasePath += $"/{pathAfterRootNew}";
        }

        {
          // don't sanitize "save_file.path_after_root" yet, we need to find and replace substrings
          string pathAfterRootOriginal = saveFile.PathAfterRoot.Replace("\\", "/", StringComparison.Ordinal);
          // replace all target ("find") patterns in the original path after root
          foreach (var pathToTransorm in ufsOverride.PathsToTransform)
          {
            string find = pathToTransorm.Find.Replace("\\", "/", StringComparison.Ordinal);
            string replace = pathToTransorm.Replace.Replace("\\", "/", StringComparison.Ordinal);
            if (!string.IsNullOrEmpty(find) && !string.IsNullOrEmpty(pathAfterRootOriginal))
            {
              // StringComparison.InvariantCultureIgnoreCase might produce unexpected results here
              // but devs might make a mistake, not sure how Steam does it
              pathAfterRootOriginal = pathAfterRootOriginal.Replace(find, replace, StringComparison.OrdinalIgnoreCase);
            }
            else if (string.IsNullOrEmpty(find) && string.IsNullOrEmpty(pathAfterRootOriginal))
            {
              // when "override.find" and "root.path" are both empty
              // it is expected to use the replace string directly
              // example: appid 2174720
              pathAfterRootOriginal = replace;
            }
            else
            {
              Log.Instance.Write(
                Log.Kind.Warning,
                $"UFS override for {saveFile.Root}@{ufsOverride.Platform} >> {ufsOverride.RootNew} has empty 'find' string, " +
                $"or original UFS has empty 'path' string, ignoring"
              );
            }
          }

          pathAfterRootOriginal = SanitizePath(pathAfterRootOriginal);
          string newPath = overrideBasePath;
          if (!string.IsNullOrEmpty(pathAfterRootOriginal))
          {
            newPath += $"/{pathAfterRootOriginal}";
          }

          paths.Add(FixupVars(newPath));
        }
      }
    }

    if (paths.Count == 0)
    {
      return;
    }

    var pathsMap = paths
      .Select((p, idx) =>
        new KeyValuePair<string, (string, string?)>(
          $"dir{idx + 1}", (p, null)
        )
      );

    var cloudSavesSection = iniFiles.GetSection("configs.app.ini", $"app::cloud_save::{iniSectionSuffix}");
    cloudSavesSection.CopyFrom(pathsMap);
  }

  readonly static string[] supported_controllers_types = [ // in order of preference
    "controller_xbox360",
    "controller_xboxone",
    "controller_steamcontroller_gordon",

    // TODO not sure about these
    "controller_ps4",
    "controller_ps5",
    "controller_switch_pro",
    "controller_neptune",
  ];

  readonly static Dictionary<string, string> keymap_digital = new()
  {
    { "button_a", "A" },
    { "button_b", "B" },
    { "button_x", "X" },
    { "button_y", "Y" },
    { "dpad_north", "DUP" },
    { "dpad_south", "DDOWN" },
    { "dpad_east", "DRIGHT" },
    { "dpad_west", "DLEFT" },
    { "button_escape", "START" },
    { "button_menu", "BACK" },
    { "left_bumper", "LBUMPER" },
    { "right_bumper", "RBUMPER" },
    { "button_back_left", "Y" },
    { "button_back_right", "A" },
    { "button_back_left_upper", "X" },
    { "button_back_right_upper", "B" },
  };
  readonly static Dictionary<string, string> keymap_left_joystick = new()
  {
    { "dpad_north", "DLJOYUP" },
    { "dpad_south", "DLJOYDOWN" },
    { "dpad_west", "DLJOYLEFT" },
    { "dpad_east", "DLJOYRIGHT" },
    { "click", "LSTICK" },
  };
  readonly static Dictionary<string, string> keymap_right_joystick = new()
  {
    { "dpad_north", "DRJOYUP" },
    { "dpad_south", "DRJOYDOWN" },
    { "dpad_west", "DRJOYLEFT" },
    { "dpad_east", "DRJOYRIGHT" },
    { "click", "RSTICK" },
  };

  // these are found in "group_source_bindings"
  readonly static HashSet<string> supported_keys_digital = [
    "switch",
    "button_diamond",
    "dpad",
  ];
  readonly static HashSet<string> supported_keys_triggers = [
    "left_trigger",
    "right_trigger",
  ];
  readonly static HashSet<string> supported_keys_joystick = [
    "joystick",
    "right_joystick",
    "dpad",
  ];

  void ParseAndSaveController()
  {
    // some apps enable their config only for "public" or a beta branch, not "default"
    static bool IsMainBranch(ControllerInfoModel info) => info.EnabledBranches.Any(br =>
      br.Equals("default", StringComparison.OrdinalIgnoreCase)
      || br.Equals("public", StringComparison.OrdinalIgnoreCase)
    );

    // main branch configs first, then the most prefered controller type
    var con = appInfoModel.ControllerInfo
      .Where(c => supported_controllers_types.Contains(c.ControllerType.ToLowerInvariant()))
      .OrderBy(c => IsMainBranch(c) ? 0 : 1)
      .ThenBy(c => Array.IndexOf(supported_controllers_types, c.ControllerType.ToLowerInvariant()))
      .FirstOrDefault();
    if (con is null)
    {
      return;
    }

    SaveControllerVdfObj(con.VdfData);

  }

  public void SaveControllerVdfObj(JsonObject con)
  {
    var controller_mappings = con.GetKeyIgnoreCase("controller_mappings").ToObjSafe();

    var groups = controller_mappings.GetKeyIgnoreCase("group").ToVdfArraySafe();
    var actions = controller_mappings.GetKeyIgnoreCase("actions").ToVdfArraySafe();
    var presets = controller_mappings.GetKeyIgnoreCase("preset").ToVdfArraySafe();

    // each group defines the controller key and its binding
    var groups_by_id = groups
      .Select(g => new KeyValuePair<uint, JsonObject>(
        (uint)g.GetKeyIgnoreCase("id").ToNumSafe(), g.ToObjSafe()
      ))
      .ToDictionary(kv => kv.Key, kv => kv.Value)
      .AsReadOnly();

    // list of supported actions
    /*
     * ex:
     * "actions": {
     *   "ui": { ... },
     *   "driving": { ... }
     * },
     */
    var supported_actions_list = actions
      .SelectMany(a => a.ToObjSafe())
      .Select(kv => kv.Key.ToUpperInvariant())
      .ToHashSet();

    /*
     * ex:
     * {   preset name
     *     /
     *   "ui": {
     *     "ui_advpage0": ["LJOY=joystick_move"],
     *        ^                 ^
     *       action name        ^
     *                         action bindings set
     *     ...
     *     ...
     *   },
     *   
     *   "driving": {
     *     "driving_abackward": ["LBUMPER"],
     *     ...
     *     ...
     *   },
     *   
     *   ...
     *   ...
     * }
     */
    var presets_actions_bindings = new Dictionary<string, Dictionary<string, HashSet<string>>>();

    /*
     * "id": 0,
     * "name": "ui",
     * "group_source_bindings": {
     *   "13": "switch active",
     *   "16": "right_trigger active",
     *   "65": "joystick active",
     *   "15": "left_trigger active",
     *   "60": "right_joystick inactive",
     *   "66": "right_joystick active"
     * }
     * 
     * each preset has:
     *   1. action name, could be in the previous list or a standalone/new one
     *   2. the key bindings (groups) of this preset
     *      * each key binding entry is a key-value pair:
     *        <group ID> - <button_name SPACE active/inactive>
     *  also notice how the last 2 key-value pairs define the same "right_joystick",
     *  but one is active (ID=66) and the other is inactive (ID=60)
     */
    foreach (var presetObj in presets)
    {
      var preset_name = presetObj.GetKeyIgnoreCase("name").ToStringSafe();
      // find this preset in the parsed actions list
      if (supported_actions_list.Count > 0 && // when the actions list is absent, we allow everything
        !supported_actions_list.Contains(preset_name.ToUpperInvariant()) &&
        !preset_name.Equals("default", StringComparison.OrdinalIgnoreCase))
      {
        continue;
      }

      var group_source_bindings = presetObj.GetKeyIgnoreCase("group_source_bindings").ToObjSafe();
      var bindings_map = new Dictionary<string, HashSet<string>>();
      foreach (var group_source_binding_kv in group_source_bindings)
      {
        uint group_number = 0;
        if (!uint.TryParse(group_source_binding_kv.Key, CultureInfo.InvariantCulture, out group_number)
            || !groups_by_id.ContainsKey(group_number))
        {
          Log.Instance.Write(Log.Kind.Debug, $"group_source_bindings with ID '{group_source_binding_kv.Key}' has bad number");
          continue;
        }

        var group_source_binding_elements = group_source_binding_kv.Value.ToStringSafe()
          .Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries)
          .Select(str => str.Trim())
          .ToArray();
        /*
         * "group_source_bindings": {
         *   "10": "switch active",
         *   "11": "button_diamond active",
         *   "12": "left_trigger inactive",
         *   "18": "left_trigger active",
         *   "13": "right_trigger inactive",
         *   "19": "right_trigger active",
         *   "14": "right_joystick active",
         *   "15": "dpad inactive",
         *   "16": "dpad active",
         *   "17": "joystick active",
         *   "21": "left_trackpad active",
         *   "20": "right_trackpad active"
         * }
         */
        if (group_source_binding_elements.Length < 2 || !group_source_binding_elements[1].Equals("active", StringComparison.OrdinalIgnoreCase))
        {
          continue;
        }

        // ex: "button_diamond", "right_trigger", "dpad" ...
        var btn_name_lower = group_source_binding_elements[0].ToLowerInvariant();
        if (supported_keys_digital.Contains(btn_name_lower))
        {
          var group = groups_by_id[group_number];
          AddInputBindings(bindings_map, group, keymap_digital);
        }

        if (supported_keys_triggers.Contains(btn_name_lower))
        {
          var group = groups_by_id[group_number];
          string group_mode = group.GetKeyIgnoreCase("mode").ToStringSafe();
          if (group_mode.Equals("trigger", StringComparison.OrdinalIgnoreCase))
          {
            foreach (var groupProp in group)
            {
              /*
               * "group": [
               *   {
               *     "id": 36,
               *     "mode": "trigger",
               *     "inputs": {
               *       ...
               *     }
               *     ...
               *     "gameactions": {
               *       "driving": "driving_abackward"
               *     }               ^
               *                     ^
               *     ...           action name
               *   }
               */
              if (groupProp.Key.Equals("gameactions", StringComparison.OrdinalIgnoreCase))
              {
                // ex: action_name = "driving_abackward"
                var action_name = groupProp.Value.GetKeyIgnoreCase(preset_name).ToStringSafe();
                string binding;
                if (btn_name_lower.Equals("left_trigger", StringComparison.OrdinalIgnoreCase))
                {
                  binding = "LTRIGGER";
                }
                else
                {
                  binding = "RTRIGGER";
                }

                string binding_with_trigger = $"{binding}=trigger";
                if (bindings_map.TryGetValue(action_name, out var action_set))
                {
                  if (!action_set.Contains(binding) && !action_set.Contains(binding_with_trigger))
                  {
                    action_set.Add(binding);
                  }
                }
                else
                {
                  bindings_map[action_name] = [binding_with_trigger];
                }
              }
              else if (groupProp.Key.Equals("inputs", StringComparison.OrdinalIgnoreCase))
              {
                string binding;
                if (btn_name_lower.Equals("left_trigger", StringComparison.OrdinalIgnoreCase))
                {
                  binding = "DLTRIGGER";
                }
                else
                {
                  binding = "DRTRIGGER";
                }
                AddInputBindings(bindings_map, group, keymap_digital, binding);
              }
            }
          }
          else
          {
            Log.Instance.Write(Log.Kind.Debug, $"group with ID [{group_number}] has unknown trigger mode '{group_mode}'");
          }
        }

        if (supported_keys_joystick.Contains(btn_name_lower))
        {
          var group = groups_by_id[group_number];
          string group_mode = group.GetKeyIgnoreCase("mode").ToStringSafe();
          if (group_mode.Equals("joystick_move", StringComparison.OrdinalIgnoreCase))
          {
            foreach (var groupProp in group)
            {
              /*
               * "group": [
               *   {
               *     "id": 36,
               *     "mode": "trigger",
               *     "inputs": {
               *       ...
               *     }
               *     ...
               *     "gameactions": {
               *       "driving": "driving_abackward"
               *     }
               *     ...
               *   }
               */
              if (groupProp.Key.Equals("gameactions", StringComparison.OrdinalIgnoreCase))
              {
                var action_name = groupProp.Value.GetKeyIgnoreCase(preset_name).ToStringSafe();
                string binding;
                if (btn_name_lower.Equals("joystick", StringComparison.OrdinalIgnoreCase))
                {
                  binding = "LJOY";
                }
                else if (btn_name_lower.Equals("right_joystick", StringComparison.OrdinalIgnoreCase))
                {
                  binding = "RJOY";
                }
                else
                {
                  binding = "DPAD";
                }

                string binding_with_joystick = $"{binding}=joystick_move";
                if (bindings_map.TryGetValue(action_name, out var action_set))
                {
                  if (!action_set.Contains(binding) && !action_set.Contains(binding_with_joystick))
                  {
                    action_set.Add(binding);
                  }
                }
                else
                {
                  bindings_map[action_name] = [binding_with_joystick];
                }
              }
              else if (groupProp.Key.Equals("inputs", StringComparison.OrdinalIgnoreCase))
              {
                string binding;
                if (btn_name_lower.Equals("joystick", StringComparison.OrdinalIgnoreCase))
                {
                  binding = "LSTICK";
                }
                else
                {
                  binding = "RSTICK";
                }
                AddInputBindings(bindings_map, group, keymap_digital, binding);
              }
            }
          }
          else if (group_mode.Equals("dpad", StringComparison.OrdinalIgnoreCase))
          {
            if (btn_name_lower.Equals("joystick", StringComparison.OrdinalIgnoreCase))
            {
              AddInputBindings(bindings_map, group, keymap_left_joystick);
            }
            else if (btn_name_lower.Equals("right_joystick", StringComparison.OrdinalIgnoreCase))
            {
              AddInputBindings(bindings_map, group, keymap_right_joystick);
            }
            else // dpad 
            {

            }
          }
          else
          {
            Log.Instance.Write(Log.Kind.Debug, $"group with ID [{group_number}] has unknown joystick mode '{group_mode}'");
          }
        }

      }

      presets_actions_bindings[preset_name] = bindings_map;
    }

    if (presets_actions_bindings.Count > 0)
    {
      Directory.CreateDirectory(controllerFolder);
      foreach (var (presetName, presetObj) in presets_actions_bindings)
      {
        List<string> filecontent = [];
        foreach (var (actionName, actionBindingsSet) in presetObj)
        {
          filecontent.Add($"{actionName}={string.Join(',', actionBindingsSet)}");
        }

        var filepath = Path.Combine(controllerFolder, $"{presetName}.txt");
        File.WriteAllLines(filepath, filecontent, Utils.Utf8EncodingNoBom);
      }
    }
    else
    {
      Log.Instance.Write(Log.Kind.Warning, $"No supported controller presets were found");
    }

  }

  void AddInputBindings(Dictionary<string, HashSet<string>> actions_bindings, JsonObject group, IReadOnlyDictionary<string, string> keymap, string? forced_btn_mapping = null)
  {
    var inputs = group.GetKeyIgnoreCase("inputs").ToVdfArraySafe();
    foreach (var inputObj in inputs)
    {
      foreach (var btnKv in inputObj.ToObjSafe()) // "left_bumper", "button_back_left", ...
      {
        foreach (var btnObj in btnKv.Value.ToVdfArraySafe())
        {
          foreach (var btnPropKv in btnObj.ToObjSafe()) // "activators", ...
          {
            foreach (var btnPropObj in btnPropKv.Value.ToVdfArraySafe())
            {
              foreach (var btnPressTypeKv in btnPropObj.ToObjSafe()) // "Full_Press", ...
              {
                foreach (var btnPressTypeObj in btnPressTypeKv.Value.ToVdfArraySafe())
                {
                  foreach (var pressTypePropsKv in btnPressTypeObj.ToObjSafe()) // "bindings", ...
                  {
                    foreach (var pressTypePropsObj in pressTypePropsKv.Value.ToVdfArraySafe())
                    {
                      foreach (var bindingKv in pressTypePropsObj.ToObjSafe()) // "binding", ...
                      {
                        if (!bindingKv.Key.Equals("binding", StringComparison.OrdinalIgnoreCase))
                        {
                          continue;
                        }

                        /*
                         * ex1:
                         * "binding": [
                         *   "game_action ui ui_advpage0, Route Advisor Navigation Page",
                         *   "game_action ui ui_mapzoom_out, Map Zoom Out"
                         * ]   ^          ^       ^
                         *     ^       category   ^
                         *     type               action name
                         * 
                         * ex2:
                         * "binding": [
                         *   "xinput_button TRIGGER_LEFT, Brake/Reverse"
                         * ]   ^              ^
                         *     ^              ^
                         *     type           action name
                         * 
                         * 1. split and trim each string => string[]
                         * 2. save each string[]         => List<string[]>
                         */
                        // each string is composed of:
                        //   1. binding type, ex: "game_action", "xinput_button", ...
                        //   2. (optional) action category, ex: "ui", should be from one of the previously parsed action list
                        //   3. action name, ex: "ui_mapzoom_out" or "TRIGGER_LEFT"

                        string current_btn_name = btnKv.Key; // "left_bumper", "button_back_left", ...

                        var binding_instructions_lists = bindingKv.Value
                          .ToVdfArraySafe()
                          .Select(obj => obj.ToStringSafe())
                          .Select(str =>
                            str.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries)
                               .Select(element => element.Trim())
                               .ToArray()
                          )
                          .Where(list => list.Length > 1); // we need at least the instruction

                        //Log.Instance.Write(Log.Kind.Debug, $"button '{current_btn_name}' has [{binding_instructions_lists.Count()}] binding instructions (group/.../activators/Full_Press/bindings/binding/[ <INSTRUCTIONS_LIST> ])");

                        foreach (var binding_instructions in binding_instructions_lists)
                        {
                          var binding_type = binding_instructions[0];
                          string? action_name = null;
                          if (binding_type.Equals("game_action", StringComparison.OrdinalIgnoreCase) && binding_instructions.Length >= 3)
                          {
                            action_name = binding_instructions[2]; // ex: "ui_mapzoom_out,"
                          }
                          else if (binding_type.Equals("xinput_button", StringComparison.OrdinalIgnoreCase) && binding_instructions.Length >= 2)
                          {
                            action_name = binding_instructions[1]; // ex: "TRIGGER_LEFT,"
                          }

                          if (action_name is null)
                          {
                            Log.Instance.Write(Log.Kind.Debug,
                              $"unsupported binding type '{binding_type}' in group inputs binding " +
                              $"(group[id={group.GetKeyIgnoreCase("id").ToNumSafe()}]/inputs/'{current_btn_name}'/.../activators/Full_Press/bindings/binding/'{string.Join(", ", binding_instructions)}')"
                            );
                            continue;
                          }

                          if (action_name.Last() == ',')
                          {
                            action_name = action_name.Substring(0, action_name.Length - 1);
                          }

                          string? btn_binding = null;
                          if (forced_btn_mapping is null)
                          {
                            if (keymap.TryGetValue(current_btn_name.ToLowerInvariant(), out var mapped_btn_binding))
                            {
                              btn_binding = mapped_btn_binding;
                            }
                            else
                            {
                              Log.Instance.Write(Log.Kind.Debug, $"keymap is missing button '{current_btn_name}'");
                              continue;
                            }
                          }
                          else
                          {
                            btn_binding = forced_btn_mapping;
                          }

                          if (btn_binding is not null)
                          {
                            HashSet<string>? action_bindings_set;
                            if (!actions_bindings.TryGetValue(action_name, out action_bindings_set))
                            {
                              action_bindings_set = [];
                              actions_bindings[action_name] = action_bindings_set;
                            }

                            action_bindings_set.Add(btn_binding);
                          }
                          else
                          {
                            Log.Instance.Write(Log.Kind.Debug, $"missing keymap for btn '{current_btn_name}' (group/inputs/<BTN_NAME>)");
                          }
                        }
                      }
                    }
                  }
                }
              }
            }
          }
        }
      }
    }

  }

  void SaveInventory()
  {
    if (appInfoModel.InventoryItems.OriginalSchema.Count == 0)
    {
      return;
    }

    JsonObject invItems = new();
    JsonObject defaultInvItems = new();
    foreach (var item in appInfoModel.InventoryItems.OriginalSchema)
    {
      var itemObj = item.ToObjSafe();
      var itemId = itemObj.GetKeyIgnoreCase("itemdefid").ToStringSafe();
      if (string.IsNullOrEmpty(itemId))
      {
        continue;
      }

      JsonObject outItem = new();
      invItems[itemId] = outItem;
      defaultInvItems[itemId] = 1;

      foreach (var (key, val) in itemObj)
      {
        JsonNode outVal;
        if (val is null)
        {
          outVal = "null";
        }
        else
        {
          switch (val.GetValueKind())
          {
            case JsonValueKind.True:
              outVal = "true";
              break;
            case JsonValueKind.False:
              outVal = "false";
              break;
            case JsonValueKind.Null:
              outVal = "null";
              break;
            case JsonValueKind.String:
            case JsonValueKind.Number:
              outVal = val.ToString();
              break;

            default:
              Log.Instance.Write(Log.Kind.Debug, $"inventory item '{itemId}' element '{key}' has unexpected JSON type '{val.GetValueKind()}'");
              outVal = val.ToString();
              break;
          }
        }

        outItem[key] = outVal;
      }
    }

    Directory.CreateDirectory(settingsFolder);
    Utils.WriteJson(invItems, Path.Combine(settingsFolder, "items.json"));
    Utils.WriteJson(defaultInvItems, Path.Combine(settingsFolder, "default_items.json"));
  }

  private static JsonNode EnsureStringsNode(JsonNode node)
  {
      if (node is JsonObject jsonObject)
      {
          var result = new JsonObject();
          foreach (var (key, value) in jsonObject)
          {
              result[key] = value?.ToString();
          }
          return result;
      }

      return JsonValue.Create(node.ToString())!;
  }

  public Task SaveAchievements(IReadOnlyList<AchievementModel> achsModels)
  {
    if (achsModels.Count == 0)
    {
      return Task.CompletedTask;
    }

    bool needDefaultIconUnlocked = false;
    bool needDefaultIconLocked = false;

    List<JsonObject> achs = [];
    foreach (var ach in achsModels.OrderBy(ach => ach.Id))
    {
      // no data means the icon was never downloaded (offline, --noachicon, failed download, stats schema tool),
      // so it won't be written to disk and the default icon must be referenced instead
      string iconUnlockedName;
      if (string.IsNullOrEmpty(ach.IconUnlocked.Name) || ach.IconUnlocked.Data.Count == 0)
      {
        iconUnlockedName = DEFAULT_ACH_ICON_RSRC_UNLOCKED;
        needDefaultIconUnlocked = true;
      }
      else
      {
        iconUnlockedName = ach.IconUnlocked.NameOnDisk;
      }

      string iconLockedName;
      if (string.IsNullOrEmpty(ach.IconLocked.Name) || ach.IconLocked.Data.Count == 0)
      {
        iconLockedName = DEFAULT_ACH_ICON_RSRC_LOCKED;
        needDefaultIconLocked = true;
      }
      else
      {
        iconLockedName = ach.IconLocked.NameOnDisk;
      }

      var obj = new JsonObject
      {
        ["name"] = ach.InternalName,
        ["hidden"] = ach.IsHidden ? 1 : 0,

        ["icon"] =
          Path.Combine(ACHIEVEMENT_IMAGE_FOLDER_NAME, iconUnlockedName).Replace('\\', '/'),
        ["icon_gray"] =
          Path.Combine(ACHIEVEMENT_IMAGE_FOLDER_NAME, ACHIEVEMENT_IMAGE_LOCKED_FOLDER_NAME, iconLockedName).Replace('\\', '/'),

        ["displayName"] = EnsureStringsNode(ach.FriendlyNameTranslations),
        ["description"] = EnsureStringsNode(ach.DescriptionTranslations),

      };
      if (ach.ProgressDetails is not null)
      {
        var progressJsonNode = ach.ProgressDetails.DeepClone();
        if (progressJsonNode.GetValueKind() == JsonValueKind.Object)
        {
          var progressObj = progressJsonNode.AsObject();
          if (progressObj.TryGetPropertyValue("min_val", out var minValJsonNode))
          {
            progressObj["min_val"] = minValJsonNode?.ToString();
          }
          if (progressObj.TryGetPropertyValue("max_val", out var maxValJsonNode))
          {
            progressObj["max_val"] = maxValJsonNode?.ToString();
          }
        }
        else
        {
          Log.Instance.Write(Log.Kind.Error, $"achievement '{ach.InternalName}' progress details is found, but it's not a JSON object");
        }
        obj["progress"] = progressJsonNode;
      }

      achs.Add(obj);
    }

    Directory.CreateDirectory(settingsFolder);
    Utils.WriteJson(achs, Path.Combine(settingsFolder, "achievements.json"));

    if (needDefaultIconUnlocked)
    {
      Log.Instance.Write(Log.Kind.Debug, $"one of the achievements is missing unlocked icon, adding default one");
      Directory.CreateDirectory(achievementsImagesFolder);
      var myType = typeof(GseGenerator);
      var iconRsrcName = $"{myType.Namespace}.Assets.{DEFAULT_ACH_ICON_RSRC_UNLOCKED}";
      var iconStream = myType.Assembly.GetManifestResourceStream(iconRsrcName)
        ?? throw new InvalidDataException($"missing resource for default unlocked achievement icon");
      using var fs = new FileStream(Path.Combine(achievementsImagesFolder, DEFAULT_ACH_ICON_RSRC_UNLOCKED), FileMode.Create, FileAccess.Write);
      iconStream.CopyTo(fs);
    }

    if (needDefaultIconLocked)
    {
      Log.Instance.Write(Log.Kind.Debug, $"one of the achievements is missing locked icon, adding default one");
      Directory.CreateDirectory(achievementsImagesLockedFolder);
      var myType = typeof(GseGenerator);
      var iconRsrcName = $"{myType.Namespace}.Assets.{DEFAULT_ACH_ICON_RSRC_LOCKED}";
      var iconStream = myType.Assembly.GetManifestResourceStream(iconRsrcName)
        ?? throw new InvalidDataException($"missing resource for default locked achievement icon");
      using var fs = new FileStream(Path.Combine(achievementsImagesLockedFolder, DEFAULT_ACH_ICON_RSRC_LOCKED), FileMode.Create, FileAccess.Write);
      iconStream.CopyTo(fs);
    }

    var iconsUnlocked = achsModels.Select(ach => ach.IconUnlocked);
    var iconsLocked = achsModels.Select(ach => ach.IconLocked);

    Task iconsUnlockedTask = Task.CompletedTask;
    Task iconsLockedTask = Task.CompletedTask;

    if (iconsUnlocked.Any(ico => ico.Data.Count > 0))
    {
      Directory.CreateDirectory(achievementsImagesFolder);
      iconsUnlockedTask = Utils.ParallelJobsAsync(iconsUnlocked, async (item, _, _, ct) =>
      {
        if (item.Data.Count == 0)
        {
          return;
        }

        var filepath = Path.Combine(achievementsImagesFolder, item.NameOnDisk);
        await File.WriteAllBytesAsync(filepath, [.. item.Data], ct).ConfigureAwait(false);
      }, 30, 5);
    }
    
    if (iconsLocked.Any(ico => ico.Data.Count > 0))
    {
      Directory.CreateDirectory(achievementsImagesLockedFolder);
      iconsLockedTask = Utils.ParallelJobsAsync(iconsLocked, async (item, _, _, ct) =>
      {
        if (item.Data.Count == 0)
        {
          return;
        }

        var filepath = Path.Combine(achievementsImagesLockedFolder, item.NameOnDisk);
        await File.WriteAllBytesAsync(filepath, [.. item.Data], ct).ConfigureAwait(false);
      }, 30, 5);
    }

    return Task.WhenAll(iconsUnlockedTask, iconsLockedTask);
  }

}
