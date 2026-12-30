// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.IO;
using System.Linq;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Etlx;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Parsers.Kernel;
using Xunit;

namespace TraceEventTests
{
    /// <summary>
    /// CPU samples carry only a thread ID, so TraceEvent finds their process through the thread events.
    /// These tests check that lookup when Windows reuses a thread ID in another process.
    /// </summary>
    public class KernelThreadReuseTests
    {
        /// <summary>
        /// Without the first thread's start (a circular trace overwrote it), only its stop tells which process it had.
        /// The later thread's start must not claim the samples taken before it.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void SamplesBelongToTheProcessThatHadTheThreadIdAtTheTime(bool hasFirstStart)
        {
            WithTrace(source =>
            {
                if (hasFirstStart) { source.Thread(TraceEventOpcode.DataCollectionStart, StartQpc + 5, FirstProcessId); }
                source.Sample(StartQpc + 10);
                source.Thread(TraceEventOpcode.Stop, StartQpc + 20, FirstProcessId);
                source.Thread(TraceEventOpcode.Start, StartQpc + 30, SecondProcessId);
                source.Sample(StartQpc + 40);
            }, FirstProcessId, SecondProcessId);
        }

        /// <summary>
        /// Threads in the opening list were already running, so they also own the samples that precede their event.
        /// </summary>
        [Fact]
        public void ThreadFromTheOpeningListOwnsEarlierSamples()
        {
            WithTrace(source =>
            {
                source.Sample(StartQpc + 10);
                source.Thread(TraceEventOpcode.DataCollectionStart, StartQpc + 20, FirstProcessId);
                source.Sample(StartQpc + 30);
            }, FirstProcessId, FirstProcessId);
        }

        #region private
        private static void WithTrace(Action<ThreadEventSource> emit, params int[] expectedProcessIds) =>
            SyntheticEtwSource.ConvertAndVerify(() => new ThreadEventSource(emit), log =>
                Assert.Equal(expectedProcessIds, log.Events.Where(e => e is SampledProfileTraceData).Select(e => e.ProcessID)));

        private unsafe sealed class ThreadEventSource : SyntheticEtwSource
        {
            public ThreadEventSource(Action<ThreadEventSource> emit) : base(StartQpc, ParentProcessId)
            {
                m_emit = emit;
            }

            public override bool Process()
            {
                m_emit(this);
                return true;
            }

            /// <summary>
            /// The kernel logs samples with -1 for both header IDs; the payload has the thread ID.
            /// </summary>
            public void Sample(long qpc)
            {
                Emit(KernelTraceEventParser.PerfInfoTaskGuid, 0, 46, qpc, threadId: -1, classic: true, payload: Payload(w =>
                {
                    w.Write(0x1000UL);
                    w.Write(ThreadId);
                    w.Write(1);
                }), processId: -1);
            }

            /// <summary>
            /// A stop is logged by the thread itself. The creator logs a start, so its header has the parent's IDs.
            /// </summary>
            public void Thread(TraceEventOpcode opcode, long qpc, int processId)
            {
                bool isStop = opcode == TraceEventOpcode.Stop;
                Emit(KernelTraceEventParser.ThreadTaskGuid, 0, (byte)opcode, qpc, isStop ? ThreadId : ParentThreadId, classic: true, payload: Payload(w =>
                {
                    w.Write(processId);
                    w.Write(ThreadId);
                    w.Write(new byte[7 * sizeof(ulong) + sizeof(int)]);     // Seven addresses and the SubProcessTag.
                }), processId: isStop ? processId : ParentProcessId);
            }

            private readonly Action<ThreadEventSource> m_emit;
        }

        private const int ThreadId = 5000;
        private const int FirstProcessId = 1234;
        private const int SecondProcessId = 5678;
        private const int ParentProcessId = 4;
        private const int ParentThreadId = 8;
        private const long StartQpc = 100_000;
        #endregion
    }
}
