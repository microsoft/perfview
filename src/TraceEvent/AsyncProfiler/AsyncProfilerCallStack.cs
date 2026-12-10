// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections;
using System.Collections.Generic;

using Microsoft.Diagnostics.Tracing.Etlx;
using Microsoft.Diagnostics.Tracing.Parsers.AsyncProfiler;

namespace Microsoft.Diagnostics.Tracing.Computers
{
    /// <summary>
    /// One recorded async call stack on a thread, active from resume until suspension or completion.
    /// Nested call stacks can overlap in time.
    /// </summary>
    /// <remarks>
    /// Obtain instances from <see cref="AsyncProfilerCallStackComputer"/>.
    /// Query results and captured-frame views remain valid across later queries.
    /// Keep the originating TraceLog open while resolving code addresses.
    /// </remarks>
    public sealed class AsyncProfilerCallStack
    {
        /// <summary>The unique process instance in the originating TraceLog.</summary>
        public ProcessIndex ProcessIndex => Thread.ProcessIndex;

        /// <summary>The OS thread identifier for this call stack.</summary>
        public ulong OsThreadId => Thread.OsThreadId;

        /// <summary>The instrumentation family that emitted this call stack.</summary>
        public AsyncProfilerCallStackKind Kind => Frames.Kind == AsyncCallstackKind.StateMachineAsync
            ? AsyncProfilerCallStackKind.StateMachineAsync
            : AsyncProfilerCallStackKind.RuntimeAsync;

        /// <summary>The captured frames, leaf-to-root, including later V1 appends.
        /// Completion progress and presentation transforms are not applied; these frames do not identify
        /// the currently executing method.</summary>
        public IReadOnlyList<AsyncProfilerCallStackFrame> CapturedFrames =>
            m_capturedFrames ??= new CapturedFrameList(this);

        /// <summary>The nesting depth (0 = outermost) of this async call stack on its thread.</summary>
        public int Depth { get; private set; }

        /// <summary>The inclusive resume timestamp in the trace's QPC domain.</summary>
        public long StartQpc { get; private set; }

        /// <summary>
        /// The exclusive end timestamp in the trace's QPC domain; <see cref="long.MaxValue"/> if open at stream end.
        /// </summary>
        public long EndQpc { get; private set; }

        #region private

        internal AsyncProfilerCallStack(
            int depth,
            AsyncProfilerCallStackFramesIndex framesIndex,
            AsyncProfilerCallStackFrames frames,
            byte continuationIndexBase,
            byte wrapperCount,
            long startQpc,
            long endQpc,
            CompletionDelta[] methodCompletions,
            CompletionDelta[] exceptionCompletions,
            long[] wrapperResets)
            : this(default, 0, depth, framesIndex, frames, continuationIndexBase, wrapperCount,
                startQpc, endQpc, methodCompletions, exceptionCompletions, wrapperResets)
        {
        }

        internal AsyncProfilerCallStack(
            AsyncProfilerThreadKey thread,
            ulong dispatcherId,
            int depth,
            AsyncProfilerCallStackFramesIndex framesIndex,
            AsyncProfilerCallStackFrames frames,
            byte continuationIndexBase,
            byte wrapperCount,
            long startQpc,
            long endQpc,
            CompletionDelta[] methodCompletions,
            CompletionDelta[] exceptionCompletions,
            long[] wrapperResets)
        {
            Reset(thread, dispatcherId, depth, framesIndex, frames, continuationIndexBase, wrapperCount,
                startQpc, endQpc, methodCompletions, exceptionCompletions, wrapperResets);
        }

        // Both flags cover this process and instrumentation kind for the configuration interval containing StartQpc.
        // Observed events do not guarantee complete capture.

        /// <summary>Whether normal method-completion events were observed.</summary>
        internal bool MethodCompletionObserved { get; set; }

        /// <summary>Whether exception-unwind events were observed.</summary>
        internal bool ExceptionCompletionObserved { get; set; }

        /// <summary>The dispatcher identifier. Multiple call stacks can share the same identifier.</summary>
        internal ulong DispatcherId { get; private set; }

        /// <summary>The continuation-wrapper slot captured at resume.</summary>
        internal byte ContinuationIndexBase { get; private set; }

        /// <summary>The continuation-wrapper pool size for this call stack, or 0 when unavailable.</summary>
        internal byte WrapperCount { get; private set; }

        internal AsyncProfilerThreadKey Thread { get; private set; }

        // Scoped to the originating async index.
        internal AsyncProfilerCallStackFramesIndex FramesIndex { get; private set; }

        internal AsyncProfilerCallStackFrames Frames { get; private set; }

        internal IReadOnlyList<CompletionDelta> MethodCompletions => _methodCompletions;

        internal IReadOnlyList<CompletionDelta> ExceptionCompletions => _exceptionCompletions;

        /// <summary>
        /// The number of leaf frames completed at or before <paramref name="timestampQpc"/>, from recorded
        /// normal-completion and exception-unwind events. Missing events are not inferred.
        /// The timestamp is not range-checked, and the count is not capped at <c>CapturedFrames.Count</c>.
        /// </summary>
        internal int GetCompletedFrameCount(long timestampQpc) =>
            Saturate((long)GetMethodCompletedFrameCount(timestampQpc) + GetExceptionCompletedFrameCount(timestampQpc));

        /// <summary>
        /// The V2 completion count derived from recorded wrapper resets and <paramref name="currentMethodIndex"/>,
        /// the physical wrapper slot at <paramref name="timestampQpc"/>.
        /// Progress is relative to <see cref="ContinuationIndexBase"/> and is clamped to zero or greater.
        /// This count already includes exceptional unwinds; do not add them again.
        /// </summary>
        /// <remarks>
        /// The timestamp and slot must refer to this call stack. Neither is range-checked,
        /// and the result is not capped at <c>CapturedFrames.Count</c>.
        /// </remarks>
        internal int GetCompletedFrameCount(long timestampQpc, int currentMethodIndex)
        {
            long completed = ((long)GetWrapperResetCount(timestampQpc) * WrapperCount) + currentMethodIndex - ContinuationIndexBase;
            return Saturate(completed);
        }

        /// <summary>
        /// The number of leaf frames completed at or before <paramref name="timestampQpc"/>, from recorded
        /// normal-completion events. Missing events are not inferred.
        /// </summary>
        internal int GetMethodCompletedFrameCount(long timestampQpc) => SumDeltasUpTo(_methodCompletions, timestampQpc);

        /// <summary>
        /// The number of leaf frames unwound at or before <paramref name="timestampQpc"/>, from recorded
        /// exception-unwind events. Missing events are not inferred.
        /// </summary>
        internal int GetExceptionCompletedFrameCount(long timestampQpc) => SumDeltasUpTo(_exceptionCompletions, timestampQpc);

        /// <summary>
        /// The number of continuation-wrapper resets recorded at or before <paramref name="timestampQpc"/>
        /// during this call stack.
        /// </summary>
        internal int GetWrapperResetCount(long timestampQpc)
        {
            int lo = 0, hi = _wrapperResets.Length;
            while (lo < hi)
            {
                int mid = (lo + hi) >> 1;
                if (_wrapperResets[mid] <= timestampQpc)
                {
                    lo = mid + 1;
                }
                else
                {
                    hi = mid;
                }
            }
            return lo;
        }

        internal void Reset(
            AsyncProfilerThreadKey thread,
            ulong dispatcherId,
            int depth,
            AsyncProfilerCallStackFramesIndex framesIndex,
            AsyncProfilerCallStackFrames frames,
            byte continuationIndexBase,
            byte wrapperCount,
            long startQpc,
            long endQpc,
            CompletionDelta[] methodCompletions,
            CompletionDelta[] exceptionCompletions,
            long[] wrapperResets)
        {
            Thread = thread;
            DispatcherId = dispatcherId;
            Depth = depth;
            FramesIndex = framesIndex;
            Frames = frames;
            ContinuationIndexBase = continuationIndexBase;
            WrapperCount = wrapperCount;
            StartQpc = startQpc;
            EndQpc = endQpc;
            _methodCompletions = methodCompletions;
            _exceptionCompletions = exceptionCompletions;
            _wrapperResets = wrapperResets;
            MethodCompletionObserved = false;
            ExceptionCompletionObserved = false;
        }

        private static int SumDeltasUpTo(CompletionDelta[] deltas, long timestampQpc)
        {
            long total = 0;
            for (int i = 0; i < deltas.Length; i++)
            {
                if (deltas[i].Qpc <= timestampQpc)
                {
                    total += deltas[i].Delta;
                }
                else
                {
                    break;
                }
            }
            return Saturate(total);
        }

        /// <summary>Clamps a frame count to [0, int.MaxValue] so corrupt deltas cannot overflow or go negative.</summary>
        private static int Saturate(long count) =>
            count <= 0 ? 0 : count >= int.MaxValue ? int.MaxValue : (int)count;

        internal readonly struct CompletionDelta
        {
            public readonly long Qpc;
            public readonly int Delta;
            public CompletionDelta(long timestampQpc, int delta)
            {
                Qpc = timestampQpc;
                Delta = delta;
            }
        }

        private sealed class CapturedFrameList : IReadOnlyList<AsyncProfilerCallStackFrame>
        {
            internal CapturedFrameList(AsyncProfilerCallStack callStack)
            {
                m_callStack = callStack;
            }

            public int Count => m_callStack.Frames.FrameCount;
            public AsyncProfilerCallStackFrame this[int index]
            {
                get
                {
                    if ((uint)index >= (uint)Count)
                    {
                        throw new ArgumentOutOfRangeException(nameof(index));
                    }

                    return new AsyncProfilerCallStackFrame(AsyncProfilerStitchedFrame.CreateAsync(m_callStack, index));
                }
            }

            public IEnumerator<AsyncProfilerCallStackFrame> GetEnumerator()
            {
                for (int i = 0; i < Count; i++)
                {
                    yield return this[i];
                }
            }

            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

            private readonly AsyncProfilerCallStack m_callStack;
        }

        // All three timelines are ordered by QPC.
        private CompletionDelta[] _methodCompletions;    // Each delta counts one completed method.
        private CompletionDelta[] _exceptionCompletions; // Each delta counts unwound frames.
        private long[] _wrapperResets;
        private IReadOnlyList<AsyncProfilerCallStackFrame> m_capturedFrames;

        #endregion
    }
}
