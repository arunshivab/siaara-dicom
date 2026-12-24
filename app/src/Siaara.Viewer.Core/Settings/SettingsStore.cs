// SIAARA Viewer. Copyright (c) Sthraas Intelligence Pvt Ltd.

using System.Globalization;
using System.Text.Json;
using Siaara.Viewer.Core.Logging;
using Siaara.Viewer.Core.Viewing;

namespace Siaara.Viewer.Core.Settings;

/// <summary>
/// Loads and saves <see cref="UserPrefs"/> (the settings, network nodes included) as JSON in the envelope format
/// (M3 Step 1, B20), atomically, keeping one previous good copy to roll back to (D9).
/// </summary>
public sealed class SettingsStore
{
    /// <summary>The settings version this code writes and reads (B11: a newer one is refused).</summary>
    public const int CurrentVersion = 1;

    /// <summary>File kind in the envelope format.</summary>
    public const string Kind = "settings";

    private readonly Lock _gate = new();
    private readonly Crypto.ProtectedFiles _files;
    private UserPrefs _current;

    /// <summary>
    /// Loads the file: defaults when missing; a damaged file is kept aside and reported, and the previous good copy is
    /// used (D9); content that opens but is not settings JSON is kept aside as .corrupt-* and defaults used.
    /// </summary>
    /// <param name="path">settings.enc.</param>
    /// <param name="files">Encrypted file access.</param>
    /// <param name="name">Logical name bound into the file (per user in the agent, B17).</param>
    /// <param name="previousCopies">Previous good copies kept (D9 default 1; an option).</param>
    public SettingsStore(string path, Crypto.ProtectedFiles files, string name = "settings", int previousCopies = 1)
        : this(path, files, name, previousCopies, machine: null)
    {
    }

    /// <summary>
    /// A user's own settings in the agent (B17): <see cref="Current"/> is the machine settings with this user's personal
    /// fields (<see cref="PersonalSettings.Names"/>) on top; only those fields are taken from this file.
    /// </summary>
    /// <param name="path">users/&lt;user&gt;/settings.enc.</param>
    /// <param name="files">Encrypted file access.</param>
    /// <param name="name">Logical name ("user:&lt;user&gt;").</param>
    /// <param name="previousCopies">Previous good copies kept (D9).</param>
    /// <param name="machine">The machine settings, or null for a plain store.</param>
    public SettingsStore(string path, Crypto.ProtectedFiles files, string name, int previousCopies, SettingsStore? machine)
    {
        FilePath = path;
        Machine = machine;
        _files = files ?? throw new ArgumentNullException(nameof(files));
        Name = name;
        PreviousCopies = Math.Max(0, previousCopies);
        _current = Load(path, files, name, PreviousCopies);
    }

    /// <summary>The machine settings under a user's settings, or null.</summary>
    public SettingsStore? Machine { get; }

    /// <summary>Logical name of the file.</summary>
    public string Name { get; }

    /// <summary>Previous good copies kept (D9).</summary>
    public int PreviousCopies { get; }

    /// <summary>The settings file.</summary>
    public string FilePath { get; }

    /// <summary>A snapshot of the settings (for a user's store: the machine settings with the user's personal fields).</summary>
    public UserPrefs Current
    {
        get
        {
            UserPrefs own;
            lock (_gate)
            {
                own = _current;
            }
            return Machine is null ? own : PersonalSettings.Merge(Machine.Current, own);
        }
    }

    /// <summary>Raised after a save.</summary>
    public event EventHandler? Changed;

    /// <summary>Changes and saves the settings.</summary>
    /// <param name="change">Mutation of a copy.</param>
    public void Update(Action<UserPrefs> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        lock (_gate)
        {
            UserPrefs copy = Clone(Machine is null ? _current : PersonalSettings.Merge(Machine.Current, _current));
            change(copy);
            _files.Write(FilePath, Kind, Name, Serialize(copy), PreviousCopies);
            _current = copy;
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Saves a whole snapshot (for a user's store only its personal fields count).</summary>
    /// <param name="prefs">The settings.</param>
    public void Replace(UserPrefs prefs)
    {
        ArgumentNullException.ThrowIfNull(prefs);
        lock (_gate)
        {
            UserPrefs copy = Clone(prefs);
            _files.Write(FilePath, Kind, Name, Serialize(copy), PreviousCopies);
            _current = copy;
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>A deep copy of settings.</summary>
    /// <param name="prefs">Settings.</param>
    /// <returns>The copy.</returns>
    public static UserPrefs Copy(UserPrefs prefs) => Clone(prefs ?? throw new ArgumentNullException(nameof(prefs)));

    /// <summary>Serializes settings.</summary>
    /// <param name="prefs">Settings.</param>
    /// <returns>UTF-8 JSON.</returns>
    public static byte[] Serialize(UserPrefs prefs) => JsonSerializer.SerializeToUtf8Bytes(prefs, SettingsJsonContext.Default.UserPrefs);

    /// <summary>Writes settings (encrypted, atomically, keeping the previous copies).</summary>
    /// <param name="path">File.</param>
    /// <param name="files">Encrypted file access.</param>
    /// <param name="prefs">Settings.</param>
    /// <param name="name">Logical name.</param>
    /// <param name="previousCopies">Previous copies kept.</param>
    public static void Save(string path, Crypto.ProtectedFiles files, UserPrefs prefs, string name = "settings", int previousCopies = 1)
    {
        ArgumentNullException.ThrowIfNull(files);
        files.Write(path, Kind, name, Serialize(prefs), previousCopies);
    }

    /// <summary>Reads settings, filling defaults.</summary>
    /// <param name="path">File.</param>
    /// <param name="files">Encrypted file access.</param>
    /// <param name="name">Logical name.</param>
    /// <param name="previousCopies">Previous copies kept.</param>
    /// <returns>Settings.</returns>
    public static UserPrefs Load(string path, Crypto.ProtectedFiles files, string name = "settings", int previousCopies = 1)
    {
        ArgumentNullException.ThrowIfNull(files);
        UserPrefs p;
        byte[]? content = files.Read(path, Kind, name, previousCopies);
        if (content is null)
        {
            p = new UserPrefs();
        }
        else
        {
            try
            {
                p = JsonSerializer.Deserialize(content, SettingsJsonContext.Default.UserPrefs) ?? new UserPrefs();
                if (p.Version > CurrentVersion)
                {
                    // B11: a newer SIAARA wrote these settings; nothing is changed and the agent does not start.
                    throw new NotSupportedException("The settings were written by a newer SIAARA version (settings version "
                        + p.Version.ToString(CultureInfo.InvariantCulture) + "); nothing was changed.");
                }
            }
            catch (JsonException)
            {
                string aside = path + ".corrupt-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
                if (File.Exists(path))
                {
                    File.Move(path, aside);
                }
                AppLog.Warn("settings", "settings file unreadable; kept aside and defaults used");
                p = new UserPrefs();
            }
        }
        WindowPresets.FillDefaults(p);
        return p;
    }

    /// <summary>Names (as in the settings JSON) of the top-level settings whose value differs between two snapshots.</summary>
    /// <param name="before">Earlier settings.</param>
    /// <param name="after">Later settings.</param>
    /// <returns>Changed names, sorted.</returns>
    public static IReadOnlyList<string> ChangedNames(UserPrefs before, UserPrefs after)
    {
        using var a = JsonDocument.Parse(Serialize(before));
        using var b = JsonDocument.Parse(Serialize(after));
        var names = new SortedSet<string>(StringComparer.Ordinal);
        foreach (JsonProperty p in a.RootElement.EnumerateObject())
        {
            if (!b.RootElement.TryGetProperty(p.Name, out JsonElement other) || other.GetRawText() != p.Value.GetRawText())
            {
                names.Add(p.Name);
            }
        }
        foreach (JsonProperty p in b.RootElement.EnumerateObject())
        {
            if (!a.RootElement.TryGetProperty(p.Name, out _))
            {
                names.Add(p.Name);
            }
        }
        return [.. names];
    }

    /// <summary>A copy of the network settings that the caller may change freely (nothing is saved by changing it).</summary>
    /// <returns>The copy.</returns>
    public Network.NetworkSetting NetworkCopy()
    {
        Network.NetworkSetting live = Current.Network;
        return JsonSerializer.Deserialize(JsonSerializer.SerializeToUtf8Bytes(live, SettingsJsonContext.Default.NetworkSetting),
            SettingsJsonContext.Default.NetworkSetting) ?? new Network.NetworkSetting();
    }

    internal static Network.DimseNodeSetting Copy(Network.DimseNodeSetting n) =>
        JsonSerializer.Deserialize(JsonSerializer.SerializeToUtf8Bytes(n, SettingsJsonContext.Default.DimseNodeSetting), SettingsJsonContext.Default.DimseNodeSetting)!;

    internal static Network.WebNodeSetting Copy(Network.WebNodeSetting n) =>
        JsonSerializer.Deserialize(JsonSerializer.SerializeToUtf8Bytes(n, SettingsJsonContext.Default.WebNodeSetting), SettingsJsonContext.Default.WebNodeSetting)!;

    private static UserPrefs Clone(UserPrefs p) =>
        JsonSerializer.Deserialize(Serialize(p), SettingsJsonContext.Default.UserPrefs) ?? new UserPrefs();
}

/// <summary>
/// Which settings are a user's own in the agent (B17: preferences and layouts per OS user) and which belong to the
/// machine (store, caches, network, receiver, agent; admin only).
/// </summary>
public static class PersonalSettings
{
    /// <summary>The personal settings, by their JSON names.</summary>
    public static IReadOnlySet<string> Names { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "theme", "displayCalibration", "stackCineFps", "multiFrameCineFps", "linearInterpolation", "presets", "overlayTemplates",
    };

    /// <summary>The machine settings with the personal fields of <paramref name="personal"/>.</summary>
    /// <param name="machine">Machine settings.</param>
    /// <param name="personal">A user's settings.</param>
    /// <returns>The merged copy.</returns>
    public static UserPrefs Merge(UserPrefs machine, UserPrefs personal)
    {
        ArgumentNullException.ThrowIfNull(machine);
        ArgumentNullException.ThrowIfNull(personal);
        UserPrefs m = System.Text.Json.JsonSerializer.Deserialize(SettingsStore.Serialize(machine), SettingsJsonContext.Default.UserPrefs) ?? new UserPrefs();
        m.Theme = personal.Theme;
        m.DisplayCalibration = personal.DisplayCalibration;
        m.StackCineFps = personal.StackCineFps;
        m.MultiFrameCineFps = personal.MultiFrameCineFps;
        m.LinearInterpolation = personal.LinearInterpolation;
        m.Presets.Clear();
        foreach (KeyValuePair<string, IList<WindowPresetSetting>> kv in personal.Presets)
        {
            m.Presets[kv.Key] = kv.Value;
        }
        m.OverlayTemplates.Clear();
        foreach (KeyValuePair<string, OverlayTemplateSetting> kv in personal.OverlayTemplates)
        {
            m.OverlayTemplates[kv.Key] = kv.Value;
        }
        return m;
    }

    /// <summary>The machine settings that differ between two snapshots (changing them needs an admin).</summary>
    /// <param name="before">Before.</param>
    /// <param name="after">After.</param>
    /// <returns>Their JSON names.</returns>
    public static IReadOnlyList<string> MachineChanges(UserPrefs before, UserPrefs after) =>
        [.. SettingsStore.ChangedNames(before, after).Where(n => !Names.Contains(n))];
}
