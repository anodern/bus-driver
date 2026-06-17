using System.Text;
using BusDriver.Core;
using Godot;

namespace BusDriver.Godot;

public partial class GameBootstrap : Node {
    [Export] public string BasePathOverride = "";
    [Export] public string DataPathOverride = "";

    public override void _Ready() {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

        if (!string.IsNullOrWhiteSpace(BasePathOverride)) {
            GamePaths.BasePath = BasePathOverride;
        }
        if (!string.IsNullOrWhiteSpace(DataPathOverride)) {
            GamePaths.DataPath = DataPathOverride;
        }

        CoreLog.InfoHandler = msg => GD.Print(msg);
        CoreLog.WarnHandler = msg => GD.PushWarning(msg);
        CoreLog.ErrorHandler = msg => GD.PushError(msg);

        if (!GamePaths.ValidateBase(out var message)) {
            GD.PushError(message);
            GD.PushWarning("Set BUS_DRIVER_BASE env var or BasePathOverride on GameBootstrap.");
        } else {
            GD.Print(message);
        }
    }
}
