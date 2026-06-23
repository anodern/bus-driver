using System.Text;
using BusDriver.Core;
using Godot;

namespace BusDriver;

public partial class GameBootstrap : Node {
    [Export] public string BasePathOverride = "";
    [Export] public string DataPathOverride = "";

    public override void _Ready() {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

        if (!string.IsNullOrWhiteSpace(DataPathOverride)) {
            GamePaths.DataPath = DataPathOverride;
        }

        var baseOverride = string.IsNullOrWhiteSpace(BasePathOverride) ? null : BasePathOverride;
        GamePaths.MountGameData(baseOverride);

        if (!GamePaths.ValidateBase(out var message)) {
            GD.PushError(message);
            GD.PushWarning("Place a base/ folder next to the executable, set BUS_DRIVER_BASE, or BasePathOverride on GameBootstrap.");
        } else {
            GD.Print(message);
        }
    }
}
