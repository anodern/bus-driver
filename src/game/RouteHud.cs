using BusDriver.Core;
using BusDriver.Core.Game;
using BusDriver.Vehicle;
using Godot;

namespace BusDriver.Game;

/// <summary>
/// Minimal mission HUD for the first vertical slice: line/phase, next stop and distance, timetable
/// state, passengers, service doors and the original score summary.
///
/// <para>Built entirely in code so the dev scene only needs the script attached; the labels are
/// driven by <see cref="RouteDriveController"/> public state each frame.</para>
/// </summary>
public partial class RouteHud : CanvasLayer {
    /// <summary>Controller whose session state is displayed.</summary>
    public RouteDriveController? Controller;

    Label _phase = null!;
    Label _nextStop = null!;
    Label _parking = null!;
    Label _parking2 = null!;
    Label _schedule = null!;
    Label _passengers = null!;
    Label _doors = null!;
    Label _score = null!;
    Label _message = null!;
    Label _finish = null!;
    VBoxContainer _namePrompt = null!;
    LineEdit _nameInput = null!;
    Button _nameConfirm = null!;
    bool _namePromptFocused;
    HighScoreTable? _resultBoard;
    string? _resultBoardSavePath;
    int _resultBoardRank = -1;

    public override void _Ready() {
        Layer = 10;
        _phase = AddPanelLine("Route", 16, 16);
        _nextStop = AddPanelLine("Next stop", 16, 52);
        _parking = AddPanelLine("Parking", 16, 88, 620f);
        _parking2 = AddPanelLine("ParkingDetail", 16, 124, 620f);
        _schedule = AddPanelLine("Schedule", 16, 160);
        _passengers = AddPanelLine("Passengers", 16, 196);
        _doors = AddPanelLine("Doors", 16, 232);
        _score = AddPanelLine("Score", 16, 268);

        _message = new Label {
            Name = "Message",
            Text = "",
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Position = new Vector2(0, 0),
            Size = new Vector2(1280, 30),
        };
        _message.AddThemeColorOverride("font_color", new Color(1f, 0.9f, 0.4f));
        _message.AddThemeFontSizeOverride("font_size", 18);
        _message.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.BottomWide);
        _message.OffsetTop = -80;
        _message.OffsetBottom = -50;
        AddChild(_message);

        _finish = new Label {
            Name = "Finish",
            Text = "",
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            Visible = false,
        };
        _finish.AddThemeColorOverride("font_color", new Color(0.7f, 1f, 0.7f));
        _finish.AddThemeFontSizeOverride("font_size", 20);
        _finish.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.CenterTop);
        _finish.OffsetTop = 40;
        _finish.OffsetLeft = -400;
        _finish.OffsetRight = 400;
        AddChild(_finish);

        // Mission-result screen: the original game asks the player to type a name for the new
        // high-score row (empty input falls back to "NoName"). Shown only while the controller
        // has a positive pending score and no result has been written yet.
        _namePrompt = new VBoxContainer {
            Name = "PlayerNamePrompt",
            Visible = false,
            Alignment = BoxContainer.AlignmentMode.Center,
            CustomMinimumSize = new Vector2(420f, 0f),
        };
        _namePrompt.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.CenterTop);
        _namePrompt.OffsetTop = 330;
        _namePrompt.OffsetBottom = 460;
        _namePrompt.OffsetLeft = -210;
        _namePrompt.OffsetRight = 210;

        var hint = new Label {
            Name = "Hint",
            Text = "Enter your name for the high-score list",
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        hint.AddThemeFontSizeOverride("font_size", 16);
        hint.AddThemeColorOverride("font_color", new Color(0.7f, 1f, 0.7f));
        _namePrompt.AddChild(hint);

        _nameInput = new LineEdit {
            Name = "PlayerName",
            PlaceholderText = "player name (default NoName)",
            MaxLength = 24,
            Alignment = HorizontalAlignment.Center,
            CustomMinimumSize = new Vector2(420f, 36f),
        };
        _nameInput.TextSubmitted += _ => SubmitPlayerName();
        _namePrompt.AddChild(_nameInput);

        _nameConfirm = new Button {
            Name = "SaveScore",
            Text = "Save score",
            CustomMinimumSize = new Vector2(420f, 36f),
        };
        _nameConfirm.Pressed += SubmitPlayerName;
        _namePrompt.AddChild(_nameConfirm);
        AddChild(_namePrompt);
    }

    void SubmitPlayerName() {
        RouteDriveController? controller = Controller;
        if (controller == null || !controller.AwaitingPlayerName) {
            return;
        }

        controller.SubmitPlayerName(_nameInput.Text);
        _nameInput.ReleaseFocus();
    }

    Label AddPanelLine(string name, float x, float y, float width = 420f) {
        var panel = new PanelContainer {
            Name = $"{name}Panel",
            Position = new Vector2(x, y),
            Size = new Vector2(width, 30),
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        var label = new Label {
            Name = $"{name}Label",
            Text = "",
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        label.AddThemeFontSizeOverride("font_size", 16);
        label.AddThemeColorOverride("font_color", new Color(0.95f, 0.95f, 0.95f));
        panel.AddChild(label);
        AddChild(panel);
        return label;
    }

    public override void _Process(double delta) {
        RouteDriveController? controller = Controller;
        if (controller == null || controller.Session == null) {
            return;
        }

        RouteSession session = controller.Session;
        _phase.Text = $"Route: {controller.Route.MissionId}   phase: {session.Phase}";
        _nextStop.Text =
            $"Next stop: #{session.NextStopIndex}  {controller.StopLabel(session.NextStopIndex)}  " +
            $"{controller.DistanceToNextStop:0} m";
        _parking.Text = FormatParkingLine(controller);
        _parking2.Text = FormatParkingDetailLine(controller);
        UpdateParkingColor(controller);
        _schedule.Text = $"Schedule: {controller.ScheduleText}";
        _passengers.Text =
            $"Passengers: {session.PassengersOnBoard}/{session.PassengerCapacity} on board, " +
            $"{session.PassengersTransported} transported";
        _doors.Text = $"Doors: {controller.Vehicle.Doors.StatusLine}" +
                      (controller.Dwelling ? $"   dwell {Mathf.Max(controller.DwellRemainingSeconds, 0f):0.0} s" : "");
        _score.Text =
            $"Score: {session.Score.DisplayedScorePercent}%   " +
            $"bonus +{session.Score.BonusPoints}   penalty -{session.Score.PenaltyPoints}";
        _message.Text = controller.LastMessage;

        RouteDebriefing? debriefing = controller.Debriefing;
        if (debriefing != null) {
            _finish.Visible = true;
            string text = "MISSION FINISHED\n" + string.Join("\n", debriefing.Lines);
            if (controller.SavePath != null) {
                text += $"\nSaved: high-score rank #{controller.SaveRank + 1} (score {session.Score.FinalScore})";
                HighScoreTable? board = GetResultBoard(controller);
                if (board != null) {
                    text += "\n\nHIGH SCORES\n" +
                            string.Join("\n", HighScoreBoard.FormatRows(board, controller.SaveRank));
                }
            } else if (controller.Finished && !controller.AwaitingPlayerName) {
                text += "\nScore not recorded (only positive scores are saved)";
            } else if (controller.AwaitingPlayerName) {
                text += "\nType a name below and press Enter to save your score";
            }
            _finish.Text = text;
        }

        _namePrompt.Visible = controller.AwaitingPlayerName;
        if (controller.AwaitingPlayerName) {
            if (!_namePromptFocused) {
                _nameInput.GrabFocus();
                _namePromptFocused = true;
            }
        } else {
            _namePromptFocused = false;
        }
    }

    /// <summary>
    /// Reads the saved mission's six-row high-score table once per save (the result overlay lists it
    /// after the player submits the name). Uses the engine-independent <see cref="HighScoreBoard"/>.
    /// </summary>
    HighScoreTable? GetResultBoard(RouteDriveController controller) {
        if (_resultBoard != null &&
            _resultBoardSavePath == controller.SavePath &&
            _resultBoardRank == controller.SaveRank) {
            return _resultBoard;
        }

        try {
            var store = new MissionSaveStore(MissionResultStore.ResolveSaveDirectory());
            _resultBoard = store.Load(controller.Route.MissionId);
            _resultBoardSavePath = controller.SavePath;
            _resultBoardRank = controller.SaveRank;
        } catch (SaveDataException exception) {
            GD.PushWarning($"RouteHud: cannot read high scores: {exception.Message}");
            _resultBoard = null;
        }

        return _resultBoard;
    }

    static string Ok(bool value) => value ? "[ok]" : "[--]";

    static string FormatParkingLine(RouteDriveController controller) {
        if (controller.Finished) {
            return "Parking: mission finished";
        }

        if (controller.Session.Phase != RouteSessionPhase.EnRoute) {
            string closing = controller.Vehicle.Doors.State == DoorState.Closing ? "   closing doors" : "";
            bool handbrake = controller.Vehicle.Aids.ParkingBrakeEngaged;
            return $"Parking: serving stop   dwell {Mathf.Max(controller.DwellRemainingSeconds, 0f):0.0} s" +
                   $"   handbrake {(handbrake ? "held" : "--")}{closing}";
        }

        float signed = controller.StopAngleSignedDegrees;
        string angle = $"{Mathf.Abs(signed):0.0}°" +
                       (controller.StopAligned ? "" : signed >= 0f ? " (right)" : " (left)");
        return $"Parking: dist {controller.DistanceToNextStop:0.0} / {controller.ArrivalRadius:0.0} m " +
               $"{Ok(controller.DistanceToNextStop <= controller.ArrivalRadius)}   " +
               $"angle {angle} / {controller.HeadingToleranceDegrees:0}° {Ok(controller.StopAligned)}";
    }

    static string FormatParkingDetailLine(RouteDriveController controller) {
        if (controller.Finished) {
            return "";
        }

        if (controller.Session.Phase != RouteSessionPhase.EnRoute) {
            // While serving (stop camera / boarding / door close) the parking metrics are reset;
            // show the service state instead of failing distance/hold checks.
            VehicleDoorSystem doors = controller.Vehicle.Doors;
            bool handbrake = controller.Vehicle.Aids.ParkingBrakeEngaged;
            return $"         serving stop   doors {doors.StatusLine}   " +
                   $"brake {(handbrake ? "held" : "--")}   " +
                   (doors.State == DoorState.Closing ? "closing doors" : "open to board / close to depart");
        }

        float speed = Mathf.Abs(controller.Vehicle.ForwardSpeed);
        string state = controller.DockingReady
            ? "READY - open doors (door key)"
            : controller.DistanceToNextStop <= controller.ArrivalRadius
                ? "hold position, align and stop"
                : "approach";
        return $"         speed {speed:0.0} / {controller.StoppedSpeedMs:0.0} m/s " +
               $"{Ok(speed <= controller.StoppedSpeedMs)}   " +
               $"hold {controller.StopHoldSeconds:0.0} / {controller.StoppedSeconds:0.0} s " +
               $"{Ok(controller.StopHoldSeconds >= controller.StoppedSeconds)}   {state}";
    }

    void UpdateParkingColor(RouteDriveController controller) {
        Color color;
        if (controller.DockingReady) {
            color = new Color(0.4f, 1f, 0.4f);
        } else if (controller.DistanceToNextStop >= 0f &&
                   controller.DistanceToNextStop <= controller.ArrivalRadius) {
            color = new Color(1f, 0.85f, 0.3f);
        } else {
            color = new Color(0.95f, 0.95f, 0.95f);
        }

        _parking.AddThemeColorOverride("font_color", color);
        _parking2.AddThemeColorOverride("font_color", color);
    }
}
