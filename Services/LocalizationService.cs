using System;
using System.Collections.Generic;

namespace CoreSpectre.Services;

public static class LocalizationService
{
    public static event Action<string>? LanguageChanged;

    private static string _currentLanguage = "EN";

    public static string CurrentLanguage
    {
        get => _currentLanguage;
        set
        {
            string normalized = value?.ToUpperInvariant() == "RU" ? "RU" : "EN";
            if (_currentLanguage != normalized)
            {
                _currentLanguage = normalized;
                HardwareTelemetry.IsRussianLanguage = IsRussian;
                LanguageChanged?.Invoke(_currentLanguage);
            }
        }
    }

    public static bool IsRussian => _currentLanguage == "RU";
    public static bool IsEnglish => _currentLanguage == "EN";
    public static IReadOnlyCollection<string> Keys => Strings.Keys;

    private static readonly Dictionary<string, (string EN, string RU)> Strings = new(StringComparer.OrdinalIgnoreCase)
    {
        // Navigation
        ["Nav.Navigation"] = ("NAVIGATION", "НАВИГАЦИЯ"),

        // Dashboard / Overview
        ["Dash.Title"] = ("System Overview", "Обзор системы"),
        ["Dash.Subtitle"] = ("Real-time hardware telemetry and background process monitoring", "Мониторинг физических ресурсов и фоновых процессов в реальном времени"),
        ["Dash.CardCpu"] = ("PROCESSOR (CPU)", "ПРОЦЕССОР (CPU)"),
        ["Dash.CardRam"] = ("PHYSICAL MEMORY", "ОПЕРАТИВНАЯ ПАМЯТЬ"),
        ["Dash.CardEnv"] = ("Gaming environment and storage status", "Состояние игрового окружения и накопителей"),
        ["Dash.GamePriority"] = ("Game Process Priority", "Приоритет игровых процессов"),
        ["Dash.HealthStatus"] = ("System Health Status", "Статус здоровья системы"),
        ["Dash.QuickActions"] = ("Quick Actions", "Быстрые действия"),
        ["Dash.FlushRam"] = ("Flush RAM Cache", "Сбросить кэш ОЗУ"),
        ["Dash.ToggleHud"] = ("Toggle HUD Overlay", "Включить HUD Оверлей"),
        ["Dash.CleanJunk"] = ("Clean Temporary Files", "Очистить временные файлы"),

        // ToolTips
        ["Tip.ToggleHud"] = ("Toggle compact floating HUD overlay", "Открыть компактный плавающий оверлей HUD"),
        ["Tip.CpuAction"] = ("Switch to CPU Optimization tab", "Перейти на вкладку Оптимизации ЦП"),
        ["Tip.RamAction"] = ("Switch to Memory Purge tab", "Перейти на вкладку Очистки ОЗУ"),

        // Storage Tab
        ["Storage.Subtitle"] = ("Monitor drive capacity and safely remove temporary cache files", "Контроль свободного места накопителей и безопасное удаление временных файлов"),
        ["Storage.Targets"] = ("SAFE CLEANUP TARGETS", "ОБЛАСТИ БЕЗОПАСНОЙ ОЧИСТКИ"),
        ["Storage.ScanBtn"] = ("Scan Cache", "Сканировать кэш"),
        ["Storage.CleanBtn"] = ("Clean System Cache", "Очистить систему"),
        ["Storage.RollbackBtn"] = ("Rollback", "Откат системы"),
        ["Storage.ConsoleTitle"] = ("ACTIVITY & CLEANUP CONSOLE", "КОНСОЛЬ АКТИВНОСТИ И ОЧИСТКИ"),
        ["Storage.CompactOsOff"] = ("CompactOS: Off", "CompactOS: Выкл"),
        ["Storage.CompactOsOn"] = ("CompactOS: On", "CompactOS: Вкл"),
        ["Storage.CompactOsEnabling"] = ("CompactOS: Enabling...", "CompactOS: Включение..."),
        ["Storage.CompactOsDisabling"] = ("CompactOS: Disabling...", "CompactOS: Отключение..."),

        // Games Tab
        ["Games.Title"] = ("Game Mode & Catalog", "Игровой модуль и каталог игр"),
        ["Games.Subtitle"] = ("Active games telemetry, priority acceleration, and installed disk libraries", "Телеметрия активных игр, повышение приоритета и каталог установленных игр"),
        ["Games.BannerTitle"] = ("Game Priority Booster", "Оптимизация приоритета игр"),
        ["Games.BannerSub"] = ("Elevates process CPU priority to High for active games (Minecraft, CS2, Dota 2, and others) to ensure maximum FPS.", "Повышает приоритет ЦП до Высокого для запущенных игр (Minecraft, CS2, Dota 2 и др.) для максимального FPS."),
        ["Games.BoostBtn"] = ("Boost Game Priority", "Повысить приоритет игр"),
        ["Games.ActiveTitle"] = ("ACTIVE GAMES", "АКТИВНЫЕ ИГРЫ"),
        ["Games.InstalledTitle"] = ("GAMES ON THIS DEVICE", "ИГРЫ НА УСТРОЙСТВЕ"),
        ["Games.InstalledSub"] = ("Scan storage drives for installed games, libraries and launchers", "Поиск установленных игр и библиотек на дисках компьютера"),
        ["Games.ScanDrivesBtn"] = ("Scan Drives", "Сканировать диски"),
        ["Games.NoActive"] = ("No games currently running.", "В данный момент игры не запущены."),
        ["Games.NoScan"] = ("No scan performed yet. Select a drive and click 'Scan Drives'.", "Сканирование еще не выполнялось. Выберите диск и нажмите 'Сканировать диски'."),

        // Settings Tab
        ["Settings.Title"] = ("Settings", "Настройки"),
        ["Settings.Subtitle"] = ("System configuration, customization and hardware specifications", "Конфигурация системы, кастомизация и информация об оборудовании"),
        ["Settings.Customization"] = ("Customization", "Кастомизация"),
        ["Settings.Language"] = ("Interface Language", "Язык интерфейса"),
        ["Settings.Theme"] = ("Interface Theme", "Тема оформления"),
        ["Settings.ThemeDark"] = ("Dark", "Тёмная"),
        ["Settings.ThemeLight"] = ("Light", "Светлая"),
        ["Settings.TimeFormat"] = ("Time Format", "Формат времени"),
        ["Settings.HudOpacity"] = ("HUD Overlay Opacity", "Прозрачность HUD оверлея"),
        ["Settings.Tabs"] = ("Navigation Tabs", "Вкладки навигации"),
        ["Settings.TabStorage"] = ("Tab Storage", "Хранилище вкладок"),
        ["Settings.ResetBtn"] = ("Reset Defaults", "Сбросить настройки"),

        // Game automation (Settings tab)
        ["Settings.GameAuto.Section"] = ("GAME AUTOMATION", "АВТОМАТИЗАЦИЯ ИГР"),
        ["Settings.GameAuto.On"] = ("Enabled", "Включено"),
        ["Settings.GameAuto.Off"] = ("Disabled", "Выключено"),
        ["Settings.GameAuto.WinMode.Title"] = ("Turn on Windows Game Mode", "Включать игровой режим Windows"),
        ["Settings.GameAuto.WinMode.Desc"] = ("When a game starts, switches on Windows Game Mode if it is off. The setting stays on afterwards.", "При запуске игры включает игровой режим Windows, если он выключен. После игры настройка остаётся включённой."),
        ["Settings.GameAuto.Mouse.Title"] = ("Disable mouse acceleration in shooters", "Отключать ускорение мыши в шутерах"),
        ["Settings.GameAuto.Mouse.Desc"] = ("Turned off while a shooter is running and restored when it closes.", "Выключается, пока запущен шутер, и возвращается после его закрытия."),
        ["Settings.GameAuto.Sticky.Title"] = ("Disable Sticky Keys in games", "Отключать залипание клавиш в играх"),
        ["Settings.GameAuto.Sticky.Desc"] = ("Stops the Sticky Keys pop-up in every game and restores it after the game closes.", "Убирает окно залипания клавиш во всех играх и возвращает его после закрытия игры."),
        ["Settings.GameAuto.Shooters.Title"] = ("Your shooters", "Свои шутеры"),
        ["Settings.GameAuto.Shooters.Desc"] = ("Extra shooter process names, comma-separated (for example: valorant, cs2). Well-known shooters are detected automatically.", "Дополнительные процессы шутеров через запятую (например: valorant, cs2). Известные шутеры определяются автоматически."),

        // Tweaks Tab
        ["Tweaks.Title"] = ("Tweaks", "Твики"),
        ["Tweaks.Subtitle"] = ("Small Windows settings for gaming and everyday comfort, switched one at a time", "Небольшие настройки Windows для игр и повседневного удобства, каждая включается отдельно"),
        ["Tweaks.Info"] = ("Tweaks change only your own user settings, need no administrator rights, and save the original value first, so \"Revert\" always puts things back as they were.", "Твики меняют только настройки вашей учётной записи, не требуют прав администратора и сначала сохраняют исходное значение, поэтому «Вернуть» всегда восстанавливает прежнее состояние."),
        ["Tweaks.Apply"] = ("Apply", "Применить"),
        ["Tweaks.Revert"] = ("Revert", "Вернуть"),
        ["Tweaks.StateApplied"] = ("Applied", "Применено"),
        ["Tweaks.StateNotApplied"] = ("Not applied", "Не применено"),
        ["Tweaks.StatePartial"] = ("Partially applied", "Применено частично"),
        ["Tweaks.NoteExplorer"] = ("Reopen File Explorer windows to see the change.", "Чтобы увидеть изменение, откройте окна Проводника заново."),
        ["Tweaks.NoteSignOut"] = ("Takes full effect after you sign out and back in.", "Полностью вступит в силу после выхода из системы и повторного входа."),
        ["Tweaks.StatusApplied"] = ("Tweak applied: {0}", "Твик применён: {0}"),
        ["Tweaks.StatusReverted"] = ("Tweak reverted: {0}", "Твик возвращён: {0}"),
        ["Tweaks.RestartExplorer"] = ("Restart Explorer", "Перезапустить Проводник"),
        ["Tweaks.RestartExplorerTip"] = ("Closes open File Explorer windows and starts it again, so shell tweaks show up", "Закрывает открытые окна Проводника и запускает его заново, чтобы изменения проводника применились"),
        ["Tweaks.RestartExplorerConfirm"] = ("File Explorer will restart: open folder windows will close, and the taskbar will disappear for a few seconds. Save anything you are copying first.", "Проводник перезапустится: открытые окна папок закроются, а панель задач на несколько секунд пропадёт. Сначала дождитесь окончания копирования файлов."),
        ["Tweaks.RestartExplorerYes"] = ("Restart", "Перезапустить"),
        ["Tweaks.RestartExplorerNo"] = ("Cancel", "Отмена"),
        ["Tweaks.StatusExplorerRestarted"] = ("File Explorer restarted", "Проводник перезапущен"),
        ["Tweaks.Group.Games"] = ("Games", "Игры"),
        ["Tweaks.Group.Input"] = ("Mouse and keyboard", "Мышь и клавиатура"),
        ["Tweaks.Group.Explorer"] = ("File Explorer", "Проводник"),
        ["Tweaks.Group.Privacy"] = ("Privacy", "Приватность"),
        ["Tweaks.Group.System"] = ("System", "Система"),
        ["Tweaks.StatusFailed"] = ("Tweak failed: {0}. {1}", "Не удалось изменить твик: {0}. {1}"),

        // Status & Messages
        ["Status.Ready"] = ("Ready", "Готов к работе")
    };

    public static string Get(string key)
    {
        if (Strings.TryGetValue(key, out var pair))
        {
            return IsRussian ? pair.RU : pair.EN;
        }
        return key;
    }

    public static string Get(string key, params object[] args)
    {
        string raw = Get(key);
        try
        {
            return string.Format(raw, args);
        }
        catch
        {
            return raw;
        }
    }
}
