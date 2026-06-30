using System;
using System.IO;
using System.Text;
using BusDriver.Core;

namespace BusDriver.Smoke;

internal static class Program {
    static int Main(string[] args) {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        if (args.Length > 0 && args[0] == "--prefab-terrain-dump") {
            string name = args.Length > 1 ? args[1] : "city5x9y";
            int origin = args.Length > 2 && int.TryParse(args[2], out int o) ? o : -1;
            PrefabTerrainDump.Run(name, origin);
            return 0;
        }
        return FsSmokeRunner.Run(args);
    }
}
