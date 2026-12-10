using System;
using BenchmarkDotNet.Attributes;
using Microsoft.Diagnostics.Tracing.Etlx;

namespace TraceEventBenchmarks
{
    /// <summary>
    /// Measures module bookkeeping for repeated Universal mapping loads and unloads.
    /// The varied cases cycle through non-overlapping address ranges in a shuffled order.
    /// </summary>
    [MemoryDiagnoser]
    public class UniversalMappingBenchmarks
    {
        [Benchmark]
        public int SameAddress20K() => LoadAndUnload(20000, 1);

        [Benchmark]
        public int VariedAddresses20K() => LoadAndUnload(20000, 4096);

        [Benchmark]
        public int VariedAddresses50K() => LoadAndUnload(50000, 10000);

        private static int LoadAndUnload(int count, int addressCount)
        {
            using (var log = (TraceLog)Activator.CreateInstance(typeof(TraceLog), nonPublic: true))
            {
                var process = log.Processes.GetOrCreateProcess(10, 1);
                for (int i = 0; i < count; i++)
                {
                    int slot = (int)(((long)i * 7919) % addressCount);
                    ulong address = 0xffffffffc0001000 + (ulong)slot * 4096;
                    long time = i * 2L + 1;
                    process.LoadedModules.UniversalMapping("[bpf]", address, address + 63, time, null, true,
                        out TraceLoadedModule module, out TraceManagedModule managedModule);
                    var lifetime = process.LoadedModules.RecordUniversalMapping(address, address + 63, time, module, managedModule);
                    lifetime.Unload(address, address + 63, time + 1);
                }

                int moduleCount = 0;
                foreach (TraceLoadedModule module in process.LoadedModules)
                {
                    moduleCount++;
                }
                return moduleCount;
            }
        }
    }
}
