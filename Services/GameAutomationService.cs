using System;
using System.Collections.Generic;
using System.Linq;

namespace CoreSpectre.Services;

/// <summary>Snapshot of the "game automation" options, taken on the UI thread and handed to the background loop.</summary>
public sealed record GameAutomationSettings(
    bool EnableWindowsGameMode,
    bool DisableMouseAccelInShooters,
    bool DisableStickyKeysInGames,
    IReadOnlyCollection<string> CustomShooters)
{
    /// <summary>True when at least one option needs the game list to be watched.</summary>
    public bool AnyEnabled => EnableWindowsGameMode || DisableMouseAccelInShooters || DisableStickyKeysInGames;
}

/// <summary>
/// Switches tweaks on and off together with games:
/// - Windows Game Mode is turned on when a game starts (and left on);
/// - mouse acceleration is turned off while a shooter runs and restored afterwards;
/// - the Sticky Keys shortcut is turned off while any game runs and restored afterwards.
/// A tweak the user already had in place is never touched and never "restored" away.
/// </summary>
public sealed class GameAutomationService
{
    public const string GameModeTweakId = "game-mode";
    public const string MouseAccelTweakId = "mouse-accel";
    public const string StickyKeysTweakId = "sticky-keys";

    /// <summary>Well-known shooter processes (lower case, no .exe). Users can add their own in Settings.</summary>
    private static readonly HashSet<string> BuiltInShooters = new(StringComparer.OrdinalIgnoreCase)
    {
        "cs2", "csgo", "hl2", "tf_win64", "left4dead2", "valorant", "valorant-win64-shipping",
        "r5apex", "r5apex_dx12", "overwatch", "rainbowsix", "rainbowsix_vulkan", "rainbowsixgame",
        "tslgame", "fortniteclient-win64-shipping", "escapefromtarkov", "destiny2",
        "modernwarfare", "cod", "blackops4", "bf2042", "bfv", "bf1", "bf4", "bf3",
        "payday2_win32_release", "payday3clientsteam-win64-shipping", "borderlands3", "borderlands2",
        "xdefiant", "halo infinite", "haloinfinite", "marvel-win64-shipping", "deltaforceclient-win64-shipping",
        "quakelive", "quakechampions", "doometernalx64vk", "farcry5", "farcry6", "pathofexile"
    };

    private readonly TweakService _tweaks;
    private readonly object _gate = new();

    private bool _gameModeHandled;
    private bool _mouseChangedByUs;
    private bool _mouseFailed;
    private bool _stickyChangedByUs;
    private bool _stickyFailed;

    public GameAutomationService(TweakService tweaks)
    {
        _tweaks = tweaks;
    }

    /// <summary>True when the process is a known shooter or listed by the user.</summary>
    public static bool IsShooter(string processName, IReadOnlyCollection<string>? custom)
    {
        string name = Normalize(processName);
        if (name.Length == 0) return false;
        if (BuiltInShooters.Contains(name)) return true;
        return custom != null && custom.Any(c => string.Equals(Normalize(c), name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Called on every telemetry tick with the games that are running right now.</summary>
    public void Update(IReadOnlyList<ActiveGameInfo> activeGames, GameAutomationSettings settings)
    {
        lock (_gate)
        {
            bool anyGame = activeGames.Count > 0;
            bool anyShooter = anyGame && activeGames.Any(g => IsShooter(g.ProcessName, settings.CustomShooters));

            // Windows Game Mode: once per gaming session, switch it on if it is not on yet.
            if (anyGame && settings.EnableWindowsGameMode)
            {
                if (!_gameModeHandled)
                {
                    _gameModeHandled = true;
                    TweakDefinition? gameMode = Find(GameModeTweakId);
                    if (gameMode != null && _tweaks.GetState(gameMode) != TweakState.Applied)
                    {
                        _tweaks.Apply(gameMode);
                    }
                }
            }
            else if (!anyGame)
            {
                _gameModeHandled = false;
            }

            FollowSession(MouseAccelTweakId, settings.DisableMouseAccelInShooters && anyShooter, ref _mouseChangedByUs, ref _mouseFailed);
            FollowSession(StickyKeysTweakId, settings.DisableStickyKeysInGames && anyGame, ref _stickyChangedByUs, ref _stickyFailed);
        }
    }

    /// <summary>Puts back everything this service changed (used when the program closes).</summary>
    public void RestoreAll()
    {
        lock (_gate)
        {
            FollowSession(MouseAccelTweakId, want: false, ref _mouseChangedByUs, ref _mouseFailed);
            FollowSession(StickyKeysTweakId, want: false, ref _stickyChangedByUs, ref _stickyFailed);
            _gameModeHandled = false;
        }
    }

    private void FollowSession(string tweakId, bool want, ref bool changedByUs, ref bool failed)
    {
        TweakDefinition? tweak = Find(tweakId);
        if (tweak == null) return;

        if (want)
        {
            if (changedByUs || failed) return;
            if (_tweaks.GetState(tweak) == TweakState.Applied) return; // the user already has it: leave it alone

            if (_tweaks.Apply(tweak).Success) changedByUs = true;
            else failed = true; // do not retry on every tick; the reason is already in the log
        }
        else
        {
            failed = false;
            if (!changedByUs) return;

            changedByUs = false; // one attempt; a failure is already in the log
            _tweaks.Revert(tweak);
        }
    }

    private TweakDefinition? Find(string id) => _tweaks.Tweaks.FirstOrDefault(t => t.Id == id);

    private static string Normalize(string? name)
    {
        string value = (name ?? string.Empty).Trim().ToLowerInvariant();
        return value.EndsWith(".exe", StringComparison.Ordinal) ? value[..^4] : value;
    }
}
