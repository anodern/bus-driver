using System;
using System.Text;
using BusDriver.Core;

namespace BusDriver.Smoke;

internal static class Program {
    static int Main(string[] args) {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return FsSmokeRunner.Run(args);
    }
}
