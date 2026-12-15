// -----------------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
// -----------------------------------------------------------------------

using BenchmarkDotNet.Running;

namespace KetPsi.Extensions.Logging.OpenTelemetry.Benchmarks
{
    internal class Program
    {
        static async System.Threading.Tasks.Task Main(string[] args)
        {
            if (args.Length > 0 && args[0] == "receiver")
            {
                await OtlpCountingReceiver.RunAsync();
                return;
            }

            if (args.Length > 2 && args[0] == "sizes")
            {
                await SenderProbe.SizesAsync(args[1], int.Parse(args[2]));
                return;
            }

            if (args.Length > 2 && args[0] == "probe")
            {
                await SenderProbe.RunAsync(args[1], int.Parse(args[2]));
                return;
            }

            if (args.Length > 1 && args[0] == "e2e")
            {
                FairEndToEnd.Run(args[1]);
                return;
            }

            // No arguments: pick benchmarks from a menu. FairOtlpComparison needs a receiver or a collector (README.md).
            BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args);
        }
    }
}
