using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using Microsoft.Win32;

namespace CoreSpectre.Services;

/// <summary>Current state of a tweak as seen in the registry.</summary>
public enum TweakState
{
    NotApplied,
    Applied,
    Partial
}

/// <summary>Extra hint shown to the user under a tweak.</summary>
public enum TweakNote
{
    None,
    ReopenExplorer,
    SignOutRequired
}

/// <summary>Section of the Tweaks tab a tweak is listed under.</summary>
public enum TweakGroup
{
    Games,
    Input,
    Explorer,
    Privacy,
    System
}

/// <summary>One registry value that a tweak changes (always under HKEY_CURRENT_USER).</summary>
/// <param name="SubKey">Key path below HKCU.</param>
/// <param name="Name">Value name.</param>
/// <param name="Kind">Only DWord and String are supported.</param>
/// <param name="Target">Value written when the tweak is applied (int for DWord, string for String).</param>
/// <param name="Default">Windows default used for revert only when no backup exists; null means "delete the value".</param>
public sealed record RegistryChange(string SubKey, string Name, RegistryValueKind Kind, object Target, object? Default);

public sealed record TweakDefinition(
    string Id,
    string EnTitle,
    string RuTitle,
    string EnDescription,
    string RuDescription,
    TweakNote Note,
    IReadOnlyList<RegistryChange> Changes,
    TweakGroup Group = TweakGroup.System);

public readonly record struct TweakResult(bool Success, string? Error);

/// <summary>Abstraction over the registry so tweaks can be tested without touching the real one.</summary>
public interface IRegistryStore
{
    bool TryGetValue(string subKey, string name, out object? value, out RegistryValueKind kind);
    void SetValue(string subKey, string name, object value, RegistryValueKind kind);
    void DeleteValue(string subKey, string name);
}

/// <summary>Real registry access limited to HKEY_CURRENT_USER (no administrator rights needed).</summary>
public sealed class CurrentUserRegistryStore : IRegistryStore
{
    public bool TryGetValue(string subKey, string name, out object? value, out RegistryValueKind kind)
    {
        value = null;
        kind = RegistryValueKind.Unknown;
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(subKey, writable: false);
            if (key == null) return false;
            value = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            if (value == null) return false;
            kind = key.GetValueKind(name);
            return true;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException or ArgumentException)
        {
            value = null;
            kind = RegistryValueKind.Unknown;
            return false;
        }
    }

    public void SetValue(string subKey, string name, object value, RegistryValueKind kind)
    {
        using RegistryKey key = Registry.CurrentUser.CreateSubKey(subKey, writable: true)
            ?? throw new IOException($"Cannot open registry key HKCU\\{subKey}.");
        key.SetValue(name, value, kind);
    }

    public void DeleteValue(string subKey, string name)
    {
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(subKey, writable: true);
        key?.DeleteValue(name, throwOnMissingValue: false);
    }
}

/// <summary>Original value of one registry entry, saved before a tweak changes it.</summary>
public sealed class TweakBackupEntry
{
    public string SubKey { get; set; } = "";
    public string Name { get; set; } = "";
    public bool Existed { get; set; }
    public string Kind { get; set; } = "";
    public string Data { get; set; } = "";
}

/// <summary>
/// Built-in tweaks. Every tweak only touches the current user's registry, needs no administrator
/// rights and can be reverted (original values are backed up before the first change).
/// </summary>
public static class TweakCatalog
{
    private const string Advanced = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";

    public static IReadOnlyList<TweakDefinition> All { get; } = new List<TweakDefinition>
    {
        new(
            "game-mode",
            "Windows Game Mode",
            "Игровой режим Windows",
            "Lets Windows prioritise the running game and hold back background updates and driver installs while you play.",
            "Windows отдаёт приоритет запущенной игре и не мешает ей фоновыми обновлениями и установкой драйверов.",
            TweakNote.None,
            new[]
            {
                new RegistryChange(@"Software\Microsoft\GameBar", "AutoGameModeEnabled", RegistryValueKind.DWord, 1, null),
                new RegistryChange(@"Software\Microsoft\GameBar", "AllowAutoGameMode", RegistryValueKind.DWord, 1, null)
            }, TweakGroup.Games),

        new(
            "game-dvr",
            "Disable background game recording",
            "Отключить фоновую запись игр",
            "Turns off Xbox Game DVR background capture, which can cost a few FPS and some disk space.",
            "Выключает фоновую запись Xbox Game DVR: она может отнимать немного FPS и места на диске.",
            TweakNote.None,
            new[]
            {
                new RegistryChange(@"System\GameConfigStore", "GameDVR_Enabled", RegistryValueKind.DWord, 0, null),
                new RegistryChange(@"Software\Microsoft\Windows\CurrentVersion\GameDVR", "AppCaptureEnabled", RegistryValueKind.DWord, 0, null)
            }, TweakGroup.Games),

        new(
            "mouse-accel",
            "Disable mouse acceleration",
            "Отключить ускорение мыши",
            "Turns off \"Enhance pointer precision\" so cursor movement matches your hand movement exactly (useful in shooters).",
            "Выключает «Повышенную точность установки указателя»: курсор двигается строго пропорционально руке (удобно в шутерах).",
            TweakNote.None,
            new[]
            {
                new RegistryChange(@"Control Panel\Mouse", "MouseSpeed", RegistryValueKind.String, "0", "1"),
                new RegistryChange(@"Control Panel\Mouse", "MouseThreshold1", RegistryValueKind.String, "0", "6"),
                new RegistryChange(@"Control Panel\Mouse", "MouseThreshold2", RegistryValueKind.String, "0", "10")
            }, TweakGroup.Input),

        new(
            "sticky-keys",
            "Disable the Sticky Keys shortcut",
            "Отключить вызов залипания клавиш",
            "Stops the Sticky Keys pop-up that appears when Shift is pressed five times in a row (common in games).",
            "Убирает окно залипания клавиш, которое появляется после пяти нажатий Shift подряд (частая беда в играх).",
            TweakNote.None,
            new[]
            {
                new RegistryChange(@"Control Panel\Accessibility\StickyKeys", "Flags", RegistryValueKind.String, "506", "510")
            }, TweakGroup.Input),

        new(
            "file-extensions",
            "Show file extensions",
            "Показывать расширения файлов",
            "Shows .exe, .txt and other extensions in File Explorer, which helps to spot disguised files.",
            "Показывает .exe, .txt и другие расширения в Проводнике, это помогает заметить замаскированные файлы.",
            TweakNote.ReopenExplorer,
            new[]
            {
                new RegistryChange(Advanced, "HideFileExt", RegistryValueKind.DWord, 0, 1)
            }, TweakGroup.Explorer),

        new(
            "hidden-files",
            "Show hidden files and folders",
            "Показывать скрытые файлы и папки",
            "Makes hidden files and folders visible in File Explorer.",
            "Делает скрытые файлы и папки видимыми в Проводнике.",
            TweakNote.ReopenExplorer,
            new[]
            {
                new RegistryChange(Advanced, "Hidden", RegistryValueKind.DWord, 1, 2)
            }, TweakGroup.Explorer),

        new(
            "advertising-id",
            "Disable advertising ID",
            "Отключить рекламный идентификатор",
            "Stops apps from using your advertising ID to show personalised ads.",
            "Запрещает приложениям использовать рекламный идентификатор для персональной рекламы.",
            TweakNote.None,
            new[]
            {
                new RegistryChange(@"Software\Microsoft\Windows\CurrentVersion\AdvertisingInfo", "Enabled", RegistryValueKind.DWord, 0, 1)
            }, TweakGroup.Privacy),

        new(
            "menu-delay",
            "Faster menus",
            "Быстрые меню",
            "Removes the short delay before sub-menus open.",
            "Убирает небольшую задержку перед открытием вложенных меню.",
            TweakNote.SignOutRequired,
            new[]
            {
                new RegistryChange(@"Control Panel\Desktop", "MenuShowDelay", RegistryValueKind.String, "0", "400")
            }, TweakGroup.System),

        new(
            "startup-delay",
            "Remove desktop startup delay",
            "Убрать задержку запуска рабочего стола",
            "Windows waits a few seconds before starting your startup apps; this removes that wait.",
            "Windows выжидает несколько секунд перед запуском автозагрузки, этот твик убирает ожидание.",
            TweakNote.SignOutRequired,
            new[]
            {
                new RegistryChange(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Serialize", "StartupDelayInMSec", RegistryValueKind.DWord, 0, null)
            }, TweakGroup.System)
    };
}

/// <summary>
/// Reads, applies and reverts tweaks. Before a tweak changes anything, the original values are saved to
/// a JSON backup, so "revert" restores exactly what the user had (including "value did not exist").
/// </summary>
public sealed class TweakService
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly IRegistryStore _registry;
    private readonly Func<string> _backupPath;
    private readonly Action<TweakDefinition>? _afterChange;
    private readonly object _gate = new();

    public IReadOnlyList<TweakDefinition> Tweaks { get; }

    /// <summary>One shared instance for the program, so the Tweaks tab and game automation never write the backup at the same time.</summary>
    public static TweakService Default { get; } = new();

    public TweakService()
        : this(new CurrentUserRegistryStore(), DefaultBackupPath, TweakCatalog.All, TweakSystemNotifier.Notify)
    {
    }

    /// <param name="afterChange">Called after a tweak was applied or reverted (asks Windows to pick the change up). Failures in it are never fatal.</param>
    public TweakService(IRegistryStore registry, Func<string> backupPath, IReadOnlyList<TweakDefinition> tweaks, Action<TweakDefinition>? afterChange = null)
    {
        _registry = registry;
        _backupPath = backupPath;
        Tweaks = tweaks;
        _afterChange = afterChange;
    }

    /// <summary>Backup file next to the user settings (so portable mode keeps it next to the program).</summary>
    public static string DefaultBackupPath()
    {
        string? dir = Path.GetDirectoryName(SettingsPersistenceService.GetSettingsPath());
        if (string.IsNullOrEmpty(dir)) dir = AppContext.BaseDirectory;
        return Path.Combine(dir, "tweaks-backup.json");
    }

    public TweakState GetState(TweakDefinition tweak)
    {
        int matching = 0;
        foreach (RegistryChange change in tweak.Changes)
        {
            if (_registry.TryGetValue(change.SubKey, change.Name, out object? value, out RegistryValueKind kind)
                && ValueEquals(value, kind, change))
            {
                matching++;
            }
        }

        if (matching == tweak.Changes.Count) return TweakState.Applied;
        return matching == 0 ? TweakState.NotApplied : TweakState.Partial;
    }

    public bool HasBackup(string tweakId)
    {
        lock (_gate)
        {
            try
            {
                return LoadBackups().ContainsKey(tweakId);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }
    }

    public TweakResult Apply(TweakDefinition tweak)
    {
        lock (_gate)
        {
            try
            {
                Dictionary<string, List<TweakBackupEntry>> backups = LoadBackups();

                // Keep the very first backup while the tweak is in place; take a fresh one when nothing of it is set.
                if (!backups.ContainsKey(tweak.Id) || GetState(tweak) == TweakState.NotApplied)
                {
                    backups[tweak.Id] = CaptureCurrent(tweak);
                    SaveBackups(backups);
                }

                try
                {
                    foreach (RegistryChange change in tweak.Changes)
                    {
                        _registry.SetValue(change.SubKey, change.Name, change.Target, change.Kind);
                    }

                    // Read the values back: a write that Windows silently dropped must not look like success.
                    if (GetState(tweak) != TweakState.Applied)
                    {
                        throw new InvalidOperationException("Windows did not keep the new value.");
                    }
                }
                catch
                {
                    // Do not leave a half-applied tweak behind.
                    try { Restore(backups[tweak.Id]); } catch (Exception restoreEx) { Logger.Warn($"Tweak '{tweak.Id}' rollback failed: {restoreEx.Message}"); }
                    throw;
                }

                Logger.Info($"Tweak applied: {tweak.Id}");
                RunAfterChange(tweak);
                return new TweakResult(true, null);
            }
            catch (Exception ex)
            {
                Logger.Warn($"Tweak '{tweak.Id}' could not be applied: {ex.Message}");
                return new TweakResult(false, ex.Message);
            }
        }
    }

    public TweakResult Revert(TweakDefinition tweak)
    {
        lock (_gate)
        {
            try
            {
                Dictionary<string, List<TweakBackupEntry>> backups = LoadBackups();
                if (backups.TryGetValue(tweak.Id, out List<TweakBackupEntry>? entries))
                {
                    Restore(entries);
                    backups.Remove(tweak.Id);
                    SaveBackups(backups);
                }
                else
                {
                    // No backup (the tweak was set by something else): fall back to the Windows default.
                    foreach (RegistryChange change in tweak.Changes)
                    {
                        if (change.Default == null)
                        {
                            _registry.DeleteValue(change.SubKey, change.Name);
                        }
                        else
                        {
                            _registry.SetValue(change.SubKey, change.Name, change.Default, change.Kind);
                        }
                    }
                }

                Logger.Info($"Tweak reverted: {tweak.Id}");
                RunAfterChange(tweak);
                return new TweakResult(true, null);
            }
            catch (Exception ex)
            {
                Logger.Warn($"Tweak '{tweak.Id}' could not be reverted: {ex.Message}");
                return new TweakResult(false, ex.Message);
            }
        }
    }

    private void RunAfterChange(TweakDefinition tweak)
    {
        if (_afterChange == null) return;
        try
        {
            _afterChange(tweak);
        }
        catch (Exception ex)
        {
            // The registry change itself succeeded; only the "tell Windows now" part failed.
            Logger.Warn($"Tweak '{tweak.Id}' could not notify Windows: {ex.Message}");
        }
    }

    private List<TweakBackupEntry> CaptureCurrent(TweakDefinition tweak)
    {
        var entries = new List<TweakBackupEntry>();
        foreach (RegistryChange change in tweak.Changes)
        {
            var entry = new TweakBackupEntry { SubKey = change.SubKey, Name = change.Name };
            if (_registry.TryGetValue(change.SubKey, change.Name, out object? value, out RegistryValueKind kind) && value != null)
            {
                entry.Existed = true;
                entry.Kind = kind.ToString();
                entry.Data = kind switch
                {
                    RegistryValueKind.DWord => Convert.ToInt32(value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture),
                    RegistryValueKind.String => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "",
                    _ => throw new NotSupportedException($"Existing value {change.Name} has an unsupported type ({kind}); nothing was changed.")
                };
            }
            entries.Add(entry);
        }
        return entries;
    }

    private void Restore(IEnumerable<TweakBackupEntry> entries)
    {
        foreach (TweakBackupEntry entry in entries)
        {
            if (!entry.Existed)
            {
                _registry.DeleteValue(entry.SubKey, entry.Name);
            }
            else if (entry.Kind == nameof(RegistryValueKind.DWord))
            {
                _registry.SetValue(entry.SubKey, entry.Name, int.Parse(entry.Data, CultureInfo.InvariantCulture), RegistryValueKind.DWord);
            }
            else if (entry.Kind == nameof(RegistryValueKind.String))
            {
                _registry.SetValue(entry.SubKey, entry.Name, entry.Data, RegistryValueKind.String);
            }
            else
            {
                throw new NotSupportedException($"Backup entry {entry.Name} has an unsupported type ({entry.Kind}).");
            }
        }
    }

    private static bool ValueEquals(object? actual, RegistryValueKind actualKind, RegistryChange change)
    {
        if (actual == null || actualKind != change.Kind) return false;
        return change.Kind switch
        {
            RegistryValueKind.DWord => Convert.ToInt32(actual, CultureInfo.InvariantCulture) == Convert.ToInt32(change.Target, CultureInfo.InvariantCulture),
            RegistryValueKind.String => string.Equals(actual as string, change.Target as string, StringComparison.Ordinal),
            _ => false
        };
    }

    private Dictionary<string, List<TweakBackupEntry>> LoadBackups()
    {
        string path = _backupPath();
        if (!File.Exists(path)) return new Dictionary<string, List<TweakBackupEntry>>(StringComparer.Ordinal);

        try
        {
            string json = File.ReadAllText(path);
            var loaded = JsonSerializer.Deserialize<Dictionary<string, List<TweakBackupEntry>>>(json, JsonOptions);
            return loaded != null
                ? new Dictionary<string, List<TweakBackupEntry>>(loaded, StringComparer.Ordinal)
                : new Dictionary<string, List<TweakBackupEntry>>(StringComparer.Ordinal);
        }
        catch (JsonException ex)
        {
            // Keep the unreadable file for inspection instead of silently losing it.
            Logger.Warn($"Tweak backup is unreadable and was set aside: {ex.Message}");
            try { File.Copy(path, path + ".corrupt", overwrite: true); } catch (IOException) { }
            return new Dictionary<string, List<TweakBackupEntry>>(StringComparer.Ordinal);
        }
    }

    private void SaveBackups(Dictionary<string, List<TweakBackupEntry>> backups)
    {
        string path = _backupPath();
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        string tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(backups, JsonOptions));
        File.Move(tmp, path, overwrite: true);
    }
}
