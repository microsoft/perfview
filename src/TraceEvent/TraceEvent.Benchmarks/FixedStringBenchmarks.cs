using BenchmarkDotNet.Attributes;
using Microsoft.Diagnostics.Tracing;
using System;
using System.Runtime.InteropServices;

namespace TraceEventBenchmarks
{
    /// <summary>
    /// Decoding of fixed-count and counted payload strings, for example TraceLogging counted strings.
    /// </summary>
    [MemoryDiagnoser]
    public class FixedStringBenchmarks
    {
        private IntPtr _unicode;
        private IntPtr _ansi;

        [Params(3, 10, 100, 400)]
        public int Length;

        [GlobalSetup]
        public void Setup()
        {
            _unicode = Marshal.StringToHGlobalUni(new string('a', Length));
            _ansi = Marshal.StringToHGlobalAnsi(new string('a', Length));
        }

        [GlobalCleanup]
        public void Cleanup()
        {
            Marshal.FreeHGlobal(_unicode);
            Marshal.FreeHGlobal(_ansi);
        }

        [Benchmark]
        public string Unicode() => TraceEventRawReaders.ReadFixedUnicodeString(_unicode, 0, Length * sizeof(char), Length);

        [Benchmark]
        public string Ansi() => TraceEventRawReaders.ReadFixedAnsiString(_ansi, 0, Length, Length);
    }
}
