using System;
using System.Collections.Generic;
using System.Linq;
using BusDriver.ConsoleHosts;
using BusDriver.Core;
using BusDriver.Core.fs;
using BusDriver.Core.Vehicle.Catalog;
using BusDriver.UI.VehicleSelect;
using BusDriver.Vehicle.Catalog;
using Godot;

namespace BusDriver.UI.VehicleSelect.dev;

/// <summary>
/// Dev preview / self-test host for the vehicle-selection window.
///
/// <para>No gameplay scene (and no real vehicle spawn) is required: the scene installs a
/// <see cref="FakeVehicleHost"/> that records <c>SwitchVehicle</c> calls, mounts the real selection
/// service/overlay and then either</para>
/// <list type="bullet">
///   <item><description>runs the headless self-test (<c>BUSDRIVER_UI_VEHICLE_SELFTEST=1</c>): catalog
///   enumeration, search/filter rules, current-vehicle marking, detail snapshots, tab switching,
///   failure/success switching, pause/input restoration, preview model construction — prints
///   <c>UiVehicleSelectPreview PASS (N checks)</c> and exits 0/1; or</description></item>
///   <item><description>saves a screenshot (<c>BUSDRIVER_UI_VEHICLE_CAPTURE=&lt;png&gt;</c>, optionally
///   <c>BUSDRIVER_UI_VEHICLE_SELECT</c>, <c>BUSDRIVER_UI_VEHICLE_TAB</c>,
///   <c>BUSDRIVER_UI_CAPTURE_LOCALE</c>, <c>BUSDRIVER_UI_CAPTURE_FRAMES</c>).</description></item>
/// </list>
/// </summary>
public partial class UiVehicleSelectPreviewScene : Control {
    const string SelftestEnv = "BUSDRIVER_UI_VEHICLE_SELFTEST";
    const string CaptureEnv = "BUSDRIVER_UI_VEHICLE_CAPTURE";
    const string CaptureFramesEnv = "BUSDRIVER_UI_CAPTURE_FRAMES";
    const string CaptureLocaleEnv = "BUSDRIVER_UI_CAPTURE_LOCALE";
    const string CaptureSelectEnv = "BUSDRIVER_UI_VEHICLE_SELECT";
    const string CaptureTabEnv = "BUSDRIVER_UI_VEHICLE_TAB";

    readonly VehicleCatalogService _catalog = VehicleCatalogService.Shared;
    FakeVehicleHost? _fakeHost;
    VehicleSelectionOverlay? _overlay;
    string _originalLocale = string.Empty;
    int _checks;
    int _failures;
    bool _finished;

    public override void _Ready() {
        ProcessMode = ProcessModeEnum.Always;
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        MouseFilter = MouseFilterEnum.Ignore;
        BuildFakeGameplay();

        bool selftest = EnvFlag(SelftestEnv);
        string capturePath = Env(CaptureEnv);
        if (!selftest && string.IsNullOrEmpty(capturePath)) {
            return;
        }
        _ = RunAsync(selftest, capturePath);
    }

    void BuildFakeGameplay() {
        var background = new ColorRect {
            Name = "VehicleSelectPreviewGameplay",
            Color = new Color(0.20f, 0.22f, 0.18f),
            MouseFilter = MouseFilterEnum.Ignore,
        };
        background.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        AddChild(background);

        var hud = new ColorRect {
            Name = "VehicleSelectPreviewHud",
            Color = new Color(0.11f, 0.10f, 0.08f),
            MouseFilter = MouseFilterEnum.Ignore,
        };
        hud.AnchorLeft = 0f;
        hud.AnchorTop = 1f;
        hud.AnchorRight = 1f;
        hud.AnchorBottom = 1f;
        hud.OffsetTop = -120f;
        AddChild(hud);
    }

    async System.Threading.Tasks.Task RunAsync(bool selftest, string capturePath) {
        await NextFramesAsync(3);
        if (selftest) {
            await RunSelftestAsync();
        } else {
            await RunCaptureAsync(capturePath);
        }
    }

    async System.Threading.Tasks.Task RunCaptureAsync(string path) {
        _originalLocale = UiL10n.Locale;
        string locale = Env(CaptureLocaleEnv);
        if (!string.IsNullOrEmpty(locale)) {
            UiL10n.SetLocale(locale);
        }
        if (!OpenFakeWindow(out string message)) {
            GD.PushError($"[ui-vehicle-preview] could not open the window: {message}");
            Finish(false);
            return;
        }
        _overlay = VehicleSelectionService.Instance.Overlay;
        string select = Env(CaptureSelectEnv);
        if (!string.IsNullOrEmpty(select)) {
            if (!_overlay!.SelectById(select)) {
                GD.PushWarning($"[ui-vehicle-preview] capture selection not found: {select}");
            }
        }
        string tab = Env(CaptureTabEnv).Trim().ToLowerInvariant();
        if (tab.Length > 0) {
            _overlay!.SelectTab(tab switch {
                "powertrain" => VehicleDetailTab.Powertrain,
                "source" => VehicleDetailTab.Source,
                _ => VehicleDetailTab.Overview,
            });
        }
        if (string.Equals(Env("BUSDRIVER_UI_VEHICLE_SCROLL"), "bottom", StringComparison.OrdinalIgnoreCase)) {
            await NextFramesAsync(2);
            if (_overlay?.FindChild("VehicleSelectionDetailScroll", true, false) is ScrollContainer scroll) {
                scroll.ScrollVertical = 100000;
            }
        }
        await NextFramesAsync(EnvInt(CaptureFramesEnv, 30));
        try {
            Image image = GetViewport().GetTexture().GetImage();
            Error error = image.SavePng(path);
            if (error == Error.Ok) {
                GD.Print($"[ui-vehicle-preview] capture saved: {path} ({image.GetWidth()}x{image.GetHeight()})");
            } else {
                GD.PushWarning($"[ui-vehicle-preview] saving screenshot failed: {error}");
            }
        } catch (Exception e) {
            GD.PushWarning($"[ui-vehicle-preview] screenshot failed: {e.Message}");
        }
        _overlay?.Close();
        RestoreLocale();
        Finish(true);
    }

    async System.Threading.Tasks.Task RunSelftestAsync() {
        SceneTree tree = GetTree();
        tree.Paused = false;
        _originalLocale = UiL10n.Locale;
        _fakeHost = new FakeVehicleHost("vehicle/driveable/XMQ61271.sii");
        ConsoleModalLock.Release(null);

        Check(GamePaths.Vfs != null, "VFS is mounted for the selection window");
        IReadOnlyList<VehicleCatalogEntry> entries = _catalog.BuildEntries(force: true);
        Check(entries.Count > 0, $"catalog enumerates drivable vehicles ({entries.Count})");
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool unique = true;
        bool canonical = true;
        foreach (VehicleCatalogEntry entry in entries) {
            unique &= ids.Add(entry.Id);
            canonical &= entry.Loader == VehicleLoaderKind.Ets2
                ? Ets2CoachCatalog.IsEntry(entry.Id)
                : !entry.Id.StartsWith("ets2:", StringComparison.OrdinalIgnoreCase);
            Check(entry.SearchText.Contains(entry.Id, StringComparison.OrdinalIgnoreCase),
                $"search text of '{entry.Id}' contains its canonical id");
        }
        Check(unique, "catalog ids are unique");
        Check(canonical, "Bus Driver and ETS2 entries keep distinct id namespaces");
        Check(entries.Any(e => SameId(e.Id, "vehicle/driveable/XMQ61271.sii")),
            "the base XMQ61271 unit is listed");
        Check(entries.Any(e => SameId(e.Id, "vehicle/driveable/xmq6127amt.sii")),
            "the config/ XMQ6127 AMT variant is listed as its own entry");
        Check(entries.Any(e => SameId(e.Id, "vehicle/driveable/bydbus1.sii")) &&
              entries.First(e => SameId(e.Id, "vehicle/driveable/bydbus1.sii")).Powertrain ==
              VehiclePowertrainKind.BatteryElectric,
            "the bydbus1 catalog entry resolves to battery-electric");
        Check(entries.Any(e => SameId(e.Id, "vehicle/driveable/bydbus2.sii")) &&
              entries.First(e => SameId(e.Id, "vehicle/driveable/bydbus2.sii")).Powertrain ==
              VehiclePowertrainKind.Hybrid,
            "the bydbus2 catalog entry resolves to parallel hybrid");

        IReadOnlyList<VehicleCatalogEntry> xmq = VehicleCatalogFilter.Apply(entries, "xmq", null, null, "");
        Check(xmq.Count > 0 && xmq.All(e => e.SearchText.Contains("xmq", StringComparison.OrdinalIgnoreCase)),
            "search matches display name/id/path case-insensitively");
        IReadOnlyList<VehicleCatalogEntry> bevOnly = VehicleCatalogFilter.Apply(entries, "",
            null, VehiclePowertrainKind.BatteryElectric, "");
        Check(bevOnly.Count > 0 &&
              bevOnly.All(e => e.Powertrain == VehiclePowertrainKind.BatteryElectric),
            "powertrain filter keeps only the requested kind");
        IReadOnlyList<VehicleCatalogEntry> ets2Only = VehicleCatalogFilter.Apply(entries, "",
            VehicleSourceCategory.Ets2, null, "");
        Check(ets2Only.All(e => e.SourceCategory == VehicleSourceCategory.Ets2),
            "source filter keeps only the requested source category");
        Check(VehicleCatalogFilter.ResolveSelection(xmq, xmq[0].Id, "") == xmq[0],
            "filtering preserves the previous selection while it stays visible");

        if (!OpenFakeWindow(out string openMessage)) {
            GD.PushError($"[ui-vehicle-preview] open failed: {openMessage}");
            Finish(false);
            return;
        }
        _overlay = VehicleSelectionService.Instance.Overlay;
        Check(_overlay != null && VehicleSelectionService.Instance.IsOpen, "the selection service opens the window");
        Check(tree.Paused, "opening the window pauses the scene tree");
        Check(ConsoleModalLock.Held && ReferenceEquals(ConsoleModalLock.Owner, _overlay),
            "the window takes the modal input guard");
        Check(_overlay!.VisibleEntries.Count == entries.Count, "the unfiltered list shows every catalog entry");
        Check(SameId(_overlay.SelectedEntry?.Id ?? "", _fakeHost.CurrentVehiclePath),
            "the current vehicle is selected by default");
        Check(_overlay.UseButton != null && _overlay.UseButton.Disabled,
            "using the current vehicle is disabled");
        Check(_overlay.Details != null && _overlay.Details.Status == VehicleDetailStatus.Ready,
            "the default detail snapshot is ready");
        Check(_overlay.Details!.Topology.Count > 0, "the diesel detail page has a power path");
        Check(_overlay.Details.Sources.Count > 0 && _overlay.Details.Sources.Any(s => s.Tracked),
            "the detail page lists tracked definition/model sources");

        _overlay.SetSearchText("xmq6127amt");
        Check(_overlay.VisibleEntries.Count >= 1 &&
              _overlay.VisibleEntries.All(e => e.SearchText.Contains("xmq6127amt", StringComparison.OrdinalIgnoreCase)),
            "the search box filters the visible list");
        _overlay.SetSearchText("");
        _overlay.SetFilters(null, VehiclePowertrainKind.BatteryElectric);
        Check(_overlay.VisibleEntries.Count > 0 &&
              _overlay.VisibleEntries.All(e => e.Powertrain == VehiclePowertrainKind.BatteryElectric),
            "the powertrain filter dropdown filters the visible list");
        _overlay.SetFilters(null, null);
        Check(_overlay.VisibleEntries.Count == entries.Count, "clearing the filters restores the full list");

        if (_overlay.SelectById("vehicle/driveable/bydbus1.sii")) {
            Check(_overlay.Details?.Powertrain == VehiclePowertrainKind.BatteryElectric,
                "BEV details report battery-electric");
            Check(_overlay.Details!.PowertrainGroups.Any(g => g.TitleKey == "ui_vehicle_group_battery"),
                "BEV details include the battery group");
            Check(_overlay.Details.Topology.Count > 0 && _overlay.Details.Topology[0].Key == "battery",
                "BEV power path starts at the battery");
        } else {
            Check(false, "bydbus1 detail snapshot can be selected");
        }
        if (_overlay.SelectById("vehicle/driveable/bydbus2.sii")) {
            Check(_overlay.Details?.Powertrain == VehiclePowertrainKind.Hybrid,
                "hybrid details report parallel hybrid");
            Check(_overlay.Details!.PowertrainGroups.Any(g =>
                    g.Parameters.Any(p => p.Key == "c0_capacity")),
                "hybrid details include the C0 coupling parameter");
            Check(_overlay.Details.Sources.Count >= 3,
                "hybrid details list definition/model/profile/transmission sources " +
                $"({_overlay.Details.Sources.Count})");
            Check(GamePaths.MountInfo != null && GamePaths.MountInfo.LayerDescriptions.Count > 0,
                "the active VFS exposes its mount layer table");
            Check(_overlay.Details.Sources.Any(s => s.Tracked && s.LayerLabel.Length > 0),
                "detail sources carry the real mount layer label");
        } else {
            Check(false, "bydbus2 detail snapshot can be selected");
        }
        _overlay.SelectTab(VehicleDetailTab.Source);
        Check(_overlay.ActiveTab == VehicleDetailTab.Source, "the source tab becomes active");
        _overlay.SelectTab(VehicleDetailTab.Overview);

        string originalPath = _fakeHost.CurrentVehiclePath;
        Check(_overlay.SelectById("vehicle/driveable/remark1.sii"), "a non-current vehicle can be selected");
        Check(_overlay.UseButton != null && !_overlay.UseButton.Disabled,
            "a non-current available vehicle enables the use button");
        _fakeHost.FailNext = true;
        _overlay.UseButton!.EmitSignal(BaseButton.SignalName.Pressed);
        await NextFramesAsync(4);
        Check(VehicleSelectionService.Instance.IsOpen, "a failed switch keeps the window open");
        Check(_overlay.StatusText.Contains("simulated", StringComparison.OrdinalIgnoreCase),
            "a failed switch shows the host's error message");
        Check(SameId(_fakeHost.CurrentVehiclePath, originalPath), "a failed switch keeps the old vehicle");
        Check(!_overlay.IsSwitching, "a failed switch clears the switching state");

        _fakeHost.FailNext = false;
        _overlay.UseButton!.EmitSignal(BaseButton.SignalName.Pressed);
        await NextFramesAsync(4);
        Check(!VehicleSelectionService.Instance.IsOpen, "a successful switch closes the window");
        Check(SameId(_fakeHost.CurrentVehiclePath, "vehicle/driveable/remark1.sii"),
            "a successful switch passes the canonical entry id to the host");
        Check(!tree.Paused, "closing after a successful switch restores the unpaused state");
        Check(!ConsoleModalLock.Held, "closing releases the modal input guard");

        Check(OpenFakeWindow(out string reopenMessage), $"the window can be reopened ({reopenMessage})");
        _overlay = VehicleSelectionService.Instance.Overlay;
        Check(tree.Paused, "reopening pauses the tree again");
        var cancel = new InputEventAction { Action = "ui_cancel", Pressed = true };
        _overlay!._UnhandledInput(cancel);
        Check(!VehicleSelectionService.Instance.IsOpen, "Esc closes the window once");
        Check(!tree.Paused, "Esc restores the unpaused state");

        tree.Paused = true;
        Check(OpenFakeWindow(out _), "the window opens while the tree is already paused");
        _overlay = VehicleSelectionService.Instance.Overlay;
        _overlay!.Close();
        Check(tree.Paused, "closing restores a pre-existing paused state");

        VehiclePreviewBuildResult preview = VehiclePreviewBuilder.Build("vehicle/driveable/XMQ61271.sii");
        Check(preview.Ok && preview.MeshInstances > 0,
            "the visual-only preview builds the XMQ body (" + preview.MeshInstances + " meshes)");
        Check(preview.HasBounds && preview.Bounds.Size.Z > 3f,
            "the preview model reports usable bounds for camera framing");
        preview.Root?.QueueFree();

        VehicleCatalogEntry? ets2 = entries.FirstOrDefault(e => e.Loader == VehicleLoaderKind.Ets2);
        if (ets2 != null) {
            Check(_overlay.SelectById(ets2.Id), "an ETS2 coach entry can be selected");
            Check(_overlay.Details?.Status == VehicleDetailStatus.Ready,
                "the ETS2 coach detail snapshot is ready");
            Check(_overlay.Details != null && !_overlay.Details.ConfigName.StartsWith("@@", StringComparison.Ordinal),
                "ETS2 detail labels never expose raw localization tokens");
            Check(_overlay.Details!.Sources.Count >= 2,
                "ETS2 details list the vehicle definition and accessory sources");
            VehiclePreviewBuildResult coach = VehiclePreviewBuilder.Build(ets2.Id);
            Check(coach.Ok && coach.MeshInstances > 0,
                $"the ETS2 coach preview builds '{ets2.Id}' ({coach.MeshInstances} meshes)");
            coach.Root?.QueueFree();
        } else {
            GD.Print("[ui-vehicle-preview] ETS2 data not mounted: ETS2 preview check skipped");
        }

        Finish(_failures == 0);
    }

    bool OpenFakeWindow(out string message) {
        _fakeHost ??= new FakeVehicleHost("vehicle/driveable/XMQ61271.sii");
        bool opened = VehicleSelectionService.Instance.TryOpen(_fakeHost, out message);
        _overlay = VehicleSelectionService.Instance.Overlay;
        return opened;
    }

    void Check(bool condition, string message) {
        _checks++;
        if (condition) {
            return;
        }
        _failures++;
        GD.PushError("[ui-vehicle-preview] FAIL: " + message);
    }

    void Finish(bool success) {
        if (_finished) {
            return;
        }
        _finished = true;
        if (success && _failures == 0) {
            GD.Print($"UiVehicleSelectPreview PASS ({_checks} checks)");
            GetTree().Quit(0);
        } else {
            GD.Print($"UiVehicleSelectPreview FAIL ({_failures}/{_checks} checks failed)");
            GetTree().Quit(1);
        }
    }

    void RestoreLocale() {
        if (!string.IsNullOrEmpty(_originalLocale)) {
            UiL10n.SetLocale(_originalLocale);
        }
    }

    async System.Threading.Tasks.Task NextFramesAsync(int frames) {
        for (int i = 0; i < frames; i++) {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }
    }

    static bool SameId(string a, string b) {
        string Canon(string value) {
            string text = (value ?? "").Trim();
            if (text.Length == 0) {
                return "";
            }
            return Ets2CoachCatalog.IsEntry(text)
                ? Ets2CoachCatalog.EntryPrefix + Ets2CoachCatalog.DefinitionPath(text)
                : GamePaths.NormalizeRelativePath(text);
        }
        return string.Equals(Canon(a), Canon(b), StringComparison.OrdinalIgnoreCase);
    }

    static string Env(string name) => System.Environment.GetEnvironmentVariable(name)?.Trim() ?? "";

    static bool EnvFlag(string name) {
        string value = Env(name);
        return value == "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase);
    }

    static int EnvInt(string name, int fallback) =>
        int.TryParse(Env(name), out int value) && value > 0 ? value : fallback;

    /// <summary>Minimal host: records the switch argument and can simulate a failed build.</summary>
    sealed class FakeVehicleHost : IVehicleConsoleHost {
        public FakeVehicleHost(string initialPath) {
            CurrentVehiclePath = initialPath;
        }

        public string CurrentVehicle => VehicleSiiLibrary.Stem(CurrentVehiclePath);

        public string CurrentVehiclePath { get; private set; }

        public bool FailNext { get; set; }

        public string LastArgument { get; private set; } = "";

        public IReadOnlyList<string> ListVehicles() {
            var list = new List<string>(VehicleSiiLibrary.ListDriveableSii());
            list.AddRange(Ets2CoachCatalog.List(GamePaths.Vfs));
            return list;
        }

        public bool SwitchVehicle(string argument, out string message) {
            LastArgument = argument;
            if (FailNext) {
                message = "vehicle: simulated switch failure";
                return false;
            }
            if (string.IsNullOrWhiteSpace(argument)) {
                message = "vehicle: empty argument";
                return false;
            }
            CurrentVehiclePath = argument;
            message = $"vehicle: fake-switched to '{argument}'";
            return true;
        }

        public bool Unstuck(out string message) {
            message = "unstuck: fake host";
            return true;
        }
    }
}
