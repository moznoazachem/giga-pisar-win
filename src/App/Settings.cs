// User settings stored as JSON in %APPDATA%\GigaPisar\settings.json.

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace GigaPisar.App;

public enum InsertMode { Type, Paste }

public sealed class Settings
{
    public const int LeftCtrlWinHotkey = 0x10000;

    /// <summary>Virtual-key code of the push-to-talk key. Default: right Ctrl.</summary>
    public int HotkeyVk { get; set; } = 0xA3;
    /// <summary>Optional folder for downloaded models (speech model and Brain); null keeps them in the data folder.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ModelsDir { get; set; }
    /// <summary>Replacement dictionary: what recognition hears → how it should be written (#18, #24).</summary>
    public List<DictionaryRule> DictionaryRules { get; set; } = new();
    public InsertMode InsertMode { get; set; } = InsertMode.Paste;
    public bool ShowOverlay { get; set; } = true;
    public bool KeepLastRecording { get; set; } = false;
    public bool FirstRunDone { get; set; } = false;
    public UiLanguage Language { get; set; } = UiLanguage.Auto;
    public bool CheckUpdates { get; set; } = true;
    /// <summary>Where the Brain thinks; Off by default.</summary>
    public BrainSource Brain { get; set; } = BrainSource.Off;
    /// <summary>Send every take through the Brain, not only those ending with "Pisar, …".</summary>
    public bool BrainEveryTake { get; set; }
    /// <summary>With "edit on the fly", a take shorter than 12 words goes in as dictated, with no request (#17).</summary>
    public bool BrainSkipShort { get; set; } = true;
    /// <summary>With text selected at the key press, the take is a command on the selection. On by default, as on macOS.</summary>
    public bool BrainOnSelection { get; set; } = true;
    /// <summary>A single dictated sentence goes in lowercase and without the closing period, like a chat reply.</summary>
    public bool SimpleSyntax { get; set; }
    /// <summary>Cut "э-э" and "м-м" out of every take, on this computer and with the Brain off (mac #52). On by default, as on Android.</summary>
    public bool DropHesitations { get; set; } = true;
    /// <summary>A mark of one's own at the end of every dictation, such as ";" (#20). Empty: none.</summary>
    public string EndMark { get; set; } = "";

    /// <summary>The speech model the person picked: "v4" or "v3". Not set until they pick one: then v3 stays
    /// wherever it is installed, and a fresh install runs the v4 it downloaded.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SpeechModel { get; set; }
    /// <summary>The one-time offer of v4 after an update was shown.</summary>
    public bool SpeechModelOffered { get; set; }

    /// <summary>Leave each dictation on the clipboard as an ordinary copy (VMs, remote desktops).</summary>
    public bool KeepOnClipboard { get; set; }

    /// <summary>A quick double press of the dictation key records without holding it (#13). On by default.</summary>
    public bool HandsFree { get; set; } = true;
    /// <summary>How many times the "stop with the key, cancel with Esc" caption was shown (first three only).</summary>
    public int HandsFreeHints { get; set; }

    /// <summary>Read-only migration from 1.0.3, where the server Brain had a single on/off switch and cleaned every take.</summary>
    [JsonPropertyName("CleanupEnabled")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? LegacyCleanupEnabled
    {
        get => null;
        set { if (value == true && Brain == BrainSource.Off) { Brain = BrainSource.Server; BrainEveryTake = true; } }
    }
    public string CleanupEndpointUrl { get; set; } = "";
    /// <summary>Plain API key in memory only; on disk it lives in <see cref="CleanupApiKeyProtected"/>.</summary>
    [JsonIgnore]
    public string CleanupApiKey { get; set; } = "";

    /// <summary>API key encrypted with DPAPI for the current Windows user (base64).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CleanupApiKeyProtected
    {
        get => CleanupApiKey.Length == 0 ? null : Protect(CleanupApiKey);
        set => CleanupApiKey = Unprotect(value);
    }

    /// <summary>Read-only migration of a plain-text key written by the first cleanup build.</summary>
    [JsonPropertyName("CleanupApiKey")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LegacyCleanupApiKey
    {
        get => null;
        set
        {
            if (string.IsNullOrEmpty(value)) return;
            if (CleanupApiKey.Length == 0) CleanupApiKey = value;
            _plainKeyOnDisk = true;
        }
    }
    public string CleanupModel { get; set; } = "";

    /// <summary>
    /// A key for every cloud service (by provider id), so switching services keeps each key, as on
    /// macOS 3.9 and Android. In memory only; on disk each one is encrypted like <see cref="CleanupApiKeyProtected"/>,
    /// which still holds the active key, so an older version finds it after a rollback.
    /// </summary>
    [JsonIgnore]
    public Dictionary<string, string> ProviderKeys { get; set; } = new();

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, string>? ProviderKeysProtected
    {
        get => ProviderKeys.Count == 0 ? null
            : ProviderKeys.Where(kv => kv.Value.Length > 0).ToDictionary(kv => kv.Key, kv => Protect(kv.Value));
        set => ProviderKeys = value == null ? new()
            : value.Select(kv => (kv.Key, Value: Unprotect(kv.Value))).Where(kv => kv.Value.Length > 0)
                   .ToDictionary(kv => kv.Key, kv => kv.Value);
    }

    /// <summary>The model last chosen for every service.</summary>
    public Dictionary<string, string> ProviderModels { get; set; } = new();
    /// <summary>Own "every take" instructions; empty means our default in the interface language.</summary>
    public string CleanupPrompt { get; set; } = "";
    [JsonIgnore]
    public string EffectiveCleanupPrompt => CleanupPrompt.Trim().Length == 0 || SpeechCleanup.IsDefaultPrompt(CleanupPrompt)
        ? SpeechCleanup.DefaultPrompt : CleanupPrompt;

    /// <summary>Where the user dragged the overlay to (screen pixels, window top-left); null means "follow the caret".</summary>
    public int? OverlayX { get; set; }
    public int? OverlayY { get; set; }

    /// <summary>Free the speech model after this many idle minutes; 0 keeps it loaded. Not set: 30 minutes
    /// on a computer with 8 GB of memory or less, otherwise never.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? FreeModelMinutes { get; set; }

    [JsonIgnore]
    public int EffectiveFreeModelMinutes => FreeModelMinutes ?? (SmallMemory ? 30 : 0);

    /// <summary>8 GB of memory or less (such a computer reports a little under 8 GiB).</summary>
    public static bool SmallMemory { get; } = LocalBrain.Memory().total is > 0 and <= (8UL << 30) + (512UL << 20);

    public static string AppDataDir => AppPaths.AppDataDir;
    public static string LocalDataDir => AppPaths.LocalDataDir;
    public static string SettingsPath => AppPaths.SettingsPath;
    public static string LogPath => AppPaths.LogPath;
    public static string LastTakePath => AppPaths.LastTakePath;

    /// <summary>Where the speech model and the local Brain are kept: a chosen folder or next to the
    /// rest of the data (the exe folder in portable mode). Applied at startup by UseModelsDir.</summary>
    private static volatile string? _modelsRoot;

    public static string DefaultModelsRoot => LocalDataDir;
    public static string ModelsRoot => _modelsRoot ?? LocalDataDir;
    public static string ModelDir => Path.Combine(ModelsRoot, "model");
    public static string BrainDir => Path.Combine(ModelsRoot, "brain");

    /// <summary>Sets the folder for models for this run; null/blank means the default.</summary>
    public static void UseModelsDir(string? path)
    {
        try
        {
            _modelsRoot = string.IsNullOrWhiteSpace(path) ? null : Path.GetFullPath(path.Trim());
        }
        catch (Exception)
        {
            _modelsRoot = null;
        }
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    [JsonIgnore]
    private bool _plainKeyOnDisk;

    public static Settings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                var s = JsonSerializer.Deserialize<Settings>(File.ReadAllText(SettingsPath), JsonOptions) ?? new Settings();
                s.DictionaryRules ??= new();
                s.ProviderKeys ??= new();
                // Up to 1.0.6 there was one key for everything: it belongs to the service that was set up.
                if (s.ProviderKeys.Count == 0 && s.CleanupApiKey.Length > 0)
                {
                    var id = (s.CleanupEndpointUrl.Length > 0 ? BrainProviders.FromUrl(s.CleanupEndpointUrl) : BrainProviders.DeepSeek).Id;
                    s.ProviderKeys[id] = s.CleanupApiKey;
                    if (s.CleanupModel.Length > 0) s.ProviderModels[id] = s.CleanupModel;
                    s._plainKeyOnDisk = true;   // write the new layout at once
                }
                if (s._plainKeyOnDisk) s.Save();   // the plain-text key from 1.0.3 leaves the disk at once, encrypted
                return s;
            }
        }
        catch (Exception e) { Log.Write($"settings load failed: {e.Message}"); }
        return new Settings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(AppDataDir);
            File.WriteAllText(SettingsPath, JsonSerializer.Serialize(this, JsonOptions));
        }
        catch (Exception e) { Log.Write($"settings save failed: {e.Message}"); }
    }

    private static readonly byte[] KeyEntropy = Encoding.UTF8.GetBytes("GigaPisar.CleanupApiKey");

    private static string Protect(string plain) =>
        Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(plain), KeyEntropy, DataProtectionScope.CurrentUser));

    private static string Unprotect(string? stored)
    {
        if (string.IsNullOrEmpty(stored)) return "";
        try
        {
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(stored), KeyEntropy, DataProtectionScope.CurrentUser));
        }
        catch (Exception e)
        {
            // Another user or machine: the key cannot be recovered, ask for it again.
            Log.Write($"api key unprotect failed: {e.GetType().Name}");
            return "";
        }
    }

    public static readonly (int vk, string ru, string en)[] HotkeyChoices =
    {
        (0xA3, "Правый Ctrl", "Right Ctrl"),
        (LeftCtrlWinHotkey, "Левый Ctrl + Win", "Left Ctrl + Win"),
        (0xA5, "Правый Alt", "Right Alt"),
        (0xA1, "Правый Shift", "Right Shift"),
        (0x14, "Caps Lock", "Caps Lock"),
        (0x91, "Scroll Lock", "Scroll Lock"),
        (0x2D, "Insert", "Insert"),
    };

    public static string HotkeyTitle(int vk)
    {
        foreach (var (k, ru, en) in HotkeyChoices) if (k == vk) return L.T(ru, en);
        return L.T($"клавиша {vk:X2}", $"key {vk:X2}");
    }
}

public static class Log
{
    private static readonly object Gate = new();

    public static void Write(string message)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Settings.LocalDataDir);
                var fi = new FileInfo(Settings.LogPath);
                if (fi.Exists && fi.Length > 1_000_000) fi.MoveTo(Settings.LogPath + ".1", overwrite: true);
                File.AppendAllText(Settings.LogPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}");
            }
        }
        catch { /* logging must never break the app */ }
    }
}
