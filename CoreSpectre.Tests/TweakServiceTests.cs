using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CoreSpectre.Services;
using Microsoft.Win32;
using Xunit;

namespace CoreSpectre.Tests;

public class TweakServiceTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "CoreSpectreTweakTests_" + Guid.NewGuid().ToString("N"));
    private readonly string _backupPath;

    public TweakServiceTests()
    {
        Directory.CreateDirectory(_tempDir);
        _backupPath = Path.Combine(_tempDir, "tweaks-backup.json");
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch (IOException) { }
    }

    /// <summary>In-memory registry: no test ever touches the real one.</summary>
    private sealed class FakeRegistry : IRegistryStore
    {
        public readonly Dictionary<(string SubKey, string Name), (object Value, RegistryValueKind Kind)> Values = new();
        public string? FailOnSetName;
        public string? DropWritesForName; // pretends the write worked, but Windows "forgets" it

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

        public void SetValue(string subKey, string name, object value, RegistryValueKind kind)
        {
            if (FailOnSetName != null && name == FailOnSetName) throw new IOException("simulated failure");
            if (DropWritesForName != null && name == DropWritesForName) return;
            Values[(subKey, name)] = (value, kind);
        }

        public void DeleteValue(string subKey, string name) => Values.Remove((subKey, name));
    }

    private static readonly TweakDefinition MouseLike = new(
        "test-mouse", "Mouse", "Мышь", "desc", "описание", TweakNote.SignOutRequired,
        new[]
        {
            new RegistryChange(@"Control Panel\Mouse", "MouseSpeed", RegistryValueKind.String, "0", "1"),
            new RegistryChange(@"Control Panel\Mouse", "MouseThreshold1", RegistryValueKind.String, "0", "6")
        });

    private static readonly TweakDefinition DwordLike = new(
        "test-dword", "Dword", "Dword", "desc", "описание", TweakNote.None,
        new[]
        {
            new RegistryChange(@"Software\Test", "Flag", RegistryValueKind.DWord, 0, null)
        });

    private TweakService CreateService(FakeRegistry registry) =>
        new(registry, () => _backupPath, new[] { MouseLike, DwordLike });

    private static void SetMouseOriginals(FakeRegistry registry)
    {
        registry.Values[(@"Control Panel\Mouse", "MouseSpeed")] = ("1", RegistryValueKind.String);
        registry.Values[(@"Control Panel\Mouse", "MouseThreshold1")] = ("6", RegistryValueKind.String);
    }

    [Fact]
    public void GetState_ReportsNotApplied_Applied_AndPartial()
    {
        var registry = new FakeRegistry();
        SetMouseOriginals(registry);
        var service = CreateService(registry);

        Assert.Equal(TweakState.NotApplied, service.GetState(MouseLike));

        registry.Values[(@"Control Panel\Mouse", "MouseSpeed")] = ("0", RegistryValueKind.String);
        Assert.Equal(TweakState.Partial, service.GetState(MouseLike));

        registry.Values[(@"Control Panel\Mouse", "MouseThreshold1")] = ("0", RegistryValueKind.String);
        Assert.Equal(TweakState.Applied, service.GetState(MouseLike));
    }

    [Fact]
    public void Apply_SetsTargetValues_AndWritesBackup()
    {
        var registry = new FakeRegistry();
        SetMouseOriginals(registry);
        var service = CreateService(registry);

        TweakResult result = service.Apply(MouseLike);

        Assert.True(result.Success, result.Error);
        Assert.Equal(TweakState.Applied, service.GetState(MouseLike));
        Assert.True(service.HasBackup(MouseLike.Id));
        Assert.True(File.Exists(_backupPath));
    }

    [Fact]
    public void Revert_RestoresOriginalValues_IncludingValuesThatDidNotExist()
    {
        var registry = new FakeRegistry();
        registry.Values[(@"Control Panel\Mouse", "MouseSpeed")] = ("2", RegistryValueKind.String); // unusual original
        // MouseThreshold1 intentionally missing, and the DWORD value does not exist either.
        var service = CreateService(registry);

        Assert.True(service.Apply(MouseLike).Success);
        Assert.True(service.Apply(DwordLike).Success);
        Assert.Equal(TweakState.Applied, service.GetState(MouseLike));

        Assert.True(service.Revert(MouseLike).Success);
        Assert.True(service.Revert(DwordLike).Success);

        Assert.Equal("2", registry.Values[(@"Control Panel\Mouse", "MouseSpeed")].Value);
        Assert.False(registry.Values.ContainsKey((@"Control Panel\Mouse", "MouseThreshold1")));
        Assert.False(registry.Values.ContainsKey((@"Software\Test", "Flag")));
        Assert.False(service.HasBackup(MouseLike.Id));
    }

    [Fact]
    public void Apply_Twice_KeepsTheFirstBackup()
    {
        var registry = new FakeRegistry();
        SetMouseOriginals(registry);
        var service = CreateService(registry);

        Assert.True(service.Apply(MouseLike).Success);
        Assert.True(service.Apply(MouseLike).Success); // second apply must not back up the already-tweaked values

        Assert.True(service.Revert(MouseLike).Success);
        Assert.Equal("1", registry.Values[(@"Control Panel\Mouse", "MouseSpeed")].Value);
        Assert.Equal("6", registry.Values[(@"Control Panel\Mouse", "MouseThreshold1")].Value);
    }

    [Fact]
    public void Revert_WithoutBackup_FallsBackToWindowsDefaults()
    {
        var registry = new FakeRegistry();
        registry.Values[(@"Control Panel\Mouse", "MouseSpeed")] = ("0", RegistryValueKind.String);
        registry.Values[(@"Control Panel\Mouse", "MouseThreshold1")] = ("0", RegistryValueKind.String);
        registry.Values[(@"Software\Test", "Flag")] = (0, RegistryValueKind.DWord);
        var service = CreateService(registry);

        Assert.True(service.Revert(MouseLike).Success);
        Assert.True(service.Revert(DwordLike).Success);

        Assert.Equal("1", registry.Values[(@"Control Panel\Mouse", "MouseSpeed")].Value);
        Assert.Equal("6", registry.Values[(@"Control Panel\Mouse", "MouseThreshold1")].Value);
        Assert.False(registry.Values.ContainsKey((@"Software\Test", "Flag"))); // Default == null means delete
    }

    [Fact]
    public void Backup_SurvivesNewServiceInstance()
    {
        var registry = new FakeRegistry();
        SetMouseOriginals(registry);

        Assert.True(CreateService(registry).Apply(MouseLike).Success);

        // Simulates restarting the program: a brand new service reads the same backup file.
        var secondRun = CreateService(registry);
        Assert.True(secondRun.HasBackup(MouseLike.Id));
        Assert.True(secondRun.Revert(MouseLike).Success);
        Assert.Equal("1", registry.Values[(@"Control Panel\Mouse", "MouseSpeed")].Value);
    }

    [Fact]
    public void Apply_RollsBackWhenAWriteFails()
    {
        var registry = new FakeRegistry();
        SetMouseOriginals(registry);
        registry.FailOnSetName = "MouseThreshold1"; // second value of the tweak fails
        var service = CreateService(registry);

        TweakResult result = service.Apply(MouseLike);

        Assert.False(result.Success);
        Assert.False(string.IsNullOrWhiteSpace(result.Error));
        // The first value must not stay changed.
        Assert.Equal("1", registry.Values[(@"Control Panel\Mouse", "MouseSpeed")].Value);
    }

    [Fact]
    public void Apply_FailsAndRollsBack_WhenWindowsDropsTheWrite()
    {
        var registry = new FakeRegistry();
        SetMouseOriginals(registry);
        registry.DropWritesForName = "MouseSpeed"; // the read-back check must notice this
        var service = CreateService(registry);

        TweakResult result = service.Apply(MouseLike);

        Assert.False(result.Success);
        Assert.Contains("did not keep", result.Error ?? "");
        Assert.Equal("1", registry.Values[(@"Control Panel\Mouse", "MouseSpeed")].Value);
        Assert.Equal("6", registry.Values[(@"Control Panel\Mouse", "MouseThreshold1")].Value); // the one that did change was rolled back
    }

    [Fact]
    public void AfterChange_RunsOnApplyAndRevert_AndItsFailureIsNotFatal()
    {
        var registry = new FakeRegistry();
        SetMouseOriginals(registry);
        var calls = new List<string>();
        var service = new TweakService(registry, () => _backupPath, new[] { MouseLike }, tweak =>
        {
            calls.Add(tweak.Id);
            throw new InvalidOperationException("Windows could not be notified");
        });

        Assert.True(service.Apply(MouseLike).Success);
        Assert.True(service.Revert(MouseLike).Success);

        Assert.Equal(new[] { "test-mouse", "test-mouse" }, calls);
        Assert.Equal("1", registry.Values[(@"Control Panel\Mouse", "MouseSpeed")].Value);
    }

    [Fact]
    public void Apply_RefusesToTouchValuesOfUnsupportedType()
    {
        var registry = new FakeRegistry();
        registry.Values[(@"Control Panel\Mouse", "MouseSpeed")] = ("%SystemRoot%", RegistryValueKind.ExpandString);
        var service = CreateService(registry);

        TweakResult result = service.Apply(MouseLike);

        Assert.False(result.Success);
        Assert.Equal("%SystemRoot%", registry.Values[(@"Control Panel\Mouse", "MouseSpeed")].Value);
        Assert.Equal(TweakState.NotApplied, service.GetState(MouseLike));
    }

    [Fact]
    public void Catalog_IsConsistent()
    {
        IReadOnlyList<TweakDefinition> all = TweakCatalog.All;
        Assert.NotEmpty(all);
        Assert.Equal(all.Count, all.Select(t => t.Id).Distinct(StringComparer.Ordinal).Count());

        foreach (TweakDefinition tweak in all)
        {
            Assert.False(string.IsNullOrWhiteSpace(tweak.EnTitle), tweak.Id);
            Assert.False(string.IsNullOrWhiteSpace(tweak.RuTitle), tweak.Id);
            Assert.False(string.IsNullOrWhiteSpace(tweak.EnDescription), tweak.Id);
            Assert.False(string.IsNullOrWhiteSpace(tweak.RuDescription), tweak.Id);
            Assert.NotEmpty(tweak.Changes);
            Assert.True(Enum.IsDefined(tweak.Group), tweak.Id);

            foreach (RegistryChange change in tweak.Changes)
            {
                Assert.False(string.IsNullOrWhiteSpace(change.SubKey), tweak.Id);
                Assert.False(string.IsNullOrWhiteSpace(change.Name), tweak.Id);
                Assert.False(change.SubKey.StartsWith("HKEY", StringComparison.OrdinalIgnoreCase), $"{tweak.Id}: only HKCU sub-keys are allowed");
                Assert.True(change.Kind is RegistryValueKind.DWord or RegistryValueKind.String, $"{tweak.Id}: unsupported kind {change.Kind}");

                if (change.Kind == RegistryValueKind.DWord)
                {
                    Assert.IsType<int>(change.Target);
                    Assert.True(change.Default is null or int, $"{tweak.Id}: default must be int or null");
                }
                else
                {
                    Assert.IsType<string>(change.Target);
                    Assert.True(change.Default is null or string, $"{tweak.Id}: default must be string or null");
                }
            }
        }
    }
}
