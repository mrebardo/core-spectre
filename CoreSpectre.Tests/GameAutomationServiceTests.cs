using System;
using System.Collections.Generic;
using System.IO;
using CoreSpectre.Services;
using Microsoft.Win32;
using Xunit;

namespace CoreSpectre.Tests;

public class GameAutomationServiceTests : IDisposable
{
    private const string MouseKey = @"Control Panel\Mouse";
    private const string StickyKey = @"Control Panel\Accessibility\StickyKeys";
    private const string GameBarKey = @"Software\Microsoft\GameBar";

    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "CoreSpectreGameAutoTests_" + Guid.NewGuid().ToString("N"));

    public GameAutomationServiceTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch (IOException) { }
    }

    /// <summary>In-memory registry: the tests never touch the real one.</summary>
    private sealed class FakeRegistry : IRegistryStore
    {
        public readonly Dictionary<(string SubKey, string Name), (object Value, RegistryValueKind Kind)> Values = new();

        public bool TryGetValue(string subKey, string name, out object? value, out RegistryValueKind kind)
        {
            if (Values.TryGetValue((subKey, name), out var entry))
            {
                value = entry.Value;
                kind = entry.Kind;
                return true;
            }
            value = null;
            kind = RegistryValueKind.Unknown;
            return false;
        }

        public void SetValue(string subKey, string name, object value, RegistryValueKind kind) => Values[(subKey, name)] = (value, kind);

        public void DeleteValue(string subKey, string name) => Values.Remove((subKey, name));

        public string Str(string subKey, string name) => (string)Values[(subKey, name)].Value;
    }

    private (GameAutomationService Service, FakeRegistry Registry) Create()
    {
        var registry = new FakeRegistry();
        registry.Values[(MouseKey, "MouseSpeed")] = ("1", RegistryValueKind.String);
        registry.Values[(MouseKey, "MouseThreshold1")] = ("6", RegistryValueKind.String);
        registry.Values[(MouseKey, "MouseThreshold2")] = ("10", RegistryValueKind.String);
        registry.Values[(StickyKey, "Flags")] = ("510", RegistryValueKind.String);

        // The real catalog is used, so these tests also guard the tweak ids the automation depends on.
        var tweaks = new TweakService(registry, () => Path.Combine(_tempDir, "tweaks-backup.json"), TweakCatalog.All);
        return (new GameAutomationService(tweaks), registry);
    }

    private static ActiveGameInfo Game(string processName) =>
        new(1, processName, processName, 0, "0%", 0, "0 MB", "Normal", false);

    private static GameAutomationSettings Settings(bool windowsMode = false, bool mouse = false, bool sticky = false, string[]? customShooters = null) =>
        new(windowsMode, mouse, sticky, customShooters ?? Array.Empty<string>());

    private static readonly IReadOnlyList<ActiveGameInfo> NoGames = Array.Empty<ActiveGameInfo>();

    [Fact]
    public void Shooter_TurnsMouseAccelerationOff_AndRestoresItWhenItCloses()
    {
        var (service, registry) = Create();
        var settings = Settings(mouse: true);

        service.Update(new[] { Game("cs2") }, settings);
        Assert.Equal("0", registry.Str(MouseKey, "MouseSpeed"));
        Assert.Equal("0", registry.Str(MouseKey, "MouseThreshold1"));

        service.Update(NoGames, settings);
        Assert.Equal("1", registry.Str(MouseKey, "MouseSpeed"));
        Assert.Equal("6", registry.Str(MouseKey, "MouseThreshold1"));
        Assert.Equal("10", registry.Str(MouseKey, "MouseThreshold2"));
    }

    [Fact]
    public void NonShooterGame_LeavesMouseAccelerationAlone()
    {
        var (service, registry) = Create();

        service.Update(new[] { Game("minecraft") }, Settings(mouse: true));

        Assert.Equal("1", registry.Str(MouseKey, "MouseSpeed"));
    }

    [Fact]
    public void CustomShooter_IsTreatedLikeAShooter()
    {
        var (service, registry) = Create();

        service.Update(new[] { Game("MyShooter") }, Settings(mouse: true, customShooters: new[] { "myshooter.exe" }));

        Assert.Equal("0", registry.Str(MouseKey, "MouseSpeed"));
    }

    [Fact]
    public void AnyGame_TurnsStickyKeysShortcutOff_AndRestoresIt()
    {
        var (service, registry) = Create();
        var settings = Settings(sticky: true);

        service.Update(new[] { Game("minecraft") }, settings);
        Assert.Equal("506", registry.Str(StickyKey, "Flags"));

        service.Update(NoGames, settings);
        Assert.Equal("510", registry.Str(StickyKey, "Flags"));
    }

    [Fact]
    public void ValueTheUserAlreadyHad_IsNeverTouchedOrRestoredAway()
    {
        var (service, registry) = Create();
        registry.Values[(StickyKey, "Flags")] = ("506", RegistryValueKind.String); // the user turned the shortcut off themselves
        var settings = Settings(sticky: true);

        service.Update(new[] { Game("minecraft") }, settings);
        service.Update(NoGames, settings);

        Assert.Equal("506", registry.Str(StickyKey, "Flags"));
    }

    [Fact]
    public void WindowsGameMode_IsSwitchedOnWhenAGameStarts_AndStaysOn()
    {
        var (service, registry) = Create();
        var settings = Settings(windowsMode: true);

        service.Update(NoGames, settings);
        Assert.False(registry.Values.ContainsKey((GameBarKey, "AutoGameModeEnabled")));

        service.Update(new[] { Game("minecraft") }, settings);
        Assert.Equal(1, registry.Values[(GameBarKey, "AutoGameModeEnabled")].Value);

        service.Update(NoGames, settings);
        Assert.Equal(1, registry.Values[(GameBarKey, "AutoGameModeEnabled")].Value);
    }

    [Fact]
    public void OptionsThatAreOff_ChangeNothing()
    {
        var (service, registry) = Create();

        service.Update(new[] { Game("cs2") }, Settings());

        Assert.Equal("1", registry.Str(MouseKey, "MouseSpeed"));
        Assert.Equal("510", registry.Str(StickyKey, "Flags"));
        Assert.False(registry.Values.ContainsKey((GameBarKey, "AutoGameModeEnabled")));
    }

    [Fact]
    public void SwitchingAnOptionOffDuringAGame_PutsTheValueBack()
    {
        var (service, registry) = Create();

        service.Update(new[] { Game("cs2") }, Settings(mouse: true));
        Assert.Equal("0", registry.Str(MouseKey, "MouseSpeed"));

        service.Update(new[] { Game("cs2") }, Settings(mouse: false));
        Assert.Equal("1", registry.Str(MouseKey, "MouseSpeed"));
    }

    [Fact]
    public void RestoreAll_PutsBackWhatTheAutomationChanged()
    {
        var (service, registry) = Create();

        service.Update(new[] { Game("cs2") }, Settings(mouse: true, sticky: true));
        service.RestoreAll();

        Assert.Equal("1", registry.Str(MouseKey, "MouseSpeed"));
        Assert.Equal("510", registry.Str(StickyKey, "Flags"));
    }

    [Theory]
    [InlineData("cs2", true)]
    [InlineData("CS2.exe", true)]
    [InlineData("VALORANT-Win64-Shipping", true)]
    [InlineData("notepad", false)]
    [InlineData("minecraft", false)]
    [InlineData("", false)]
    public void IsShooter_RecognisesKnownShooters(string processName, bool expected)
    {
        Assert.Equal(expected, GameAutomationService.IsShooter(processName, null));
    }
}
