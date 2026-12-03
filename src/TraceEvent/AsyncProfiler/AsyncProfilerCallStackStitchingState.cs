// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Generic;

namespace Microsoft.Diagnostics.Tracing.Computers
{
    /// <summary>
    /// Carries the matching results used by the stitcher, pipeline helpers, and presentation passes.
    /// Diagnostics report these results but do not determine them.
    /// </summary>
    internal sealed class AsyncProfilerCallStackStitchingState
    {
        /// <summary>Active call stacks consumed by structural stitching, including retained physical fallbacks.</summary>
        public int ProcessedCallStackCount { get; set; }

        /// <summary>
        /// Whether stitching has found no missing dispatch boundary or conflicting resolved current method.
        /// False until stitching begins. Individual edits still require their own ownership checks.
        /// </summary>
        public bool HasConsistentPhysicalAlignment { get; set; }

        /// <summary>V1 call stacks whose completion position remains ambiguous after any recovery.</summary>
        public int UnresolvedV1CompletionCount { get; set; }

        /// <summary>Whether the inner V2 call stack retained its physical layout instead of being spliced.</summary>
        public bool UsesV2SynchronousLayout { get; set; }

        /// <summary>
        /// The index of the leaf-most call stack in the current stitch pass that was still open at trace end and
        /// was not verified by the physical stack, or -1. Its end events can be missing, so it may be stale.
        /// </summary>
        public int FirstUnverifiedOpenCallStack { get; set; } = -1;

        /// <summary>
        /// Why <see cref="FirstUnverifiedOpenCallStack"/> was not verified. Set only when step tracing is enabled,
        /// so the final trace note can name the reason after later stitch passes clear their own notes.
        /// </summary>
        public string FirstUnverifiedOpenCallStackReason { get; set; }

        /// <summary>
        /// Open call stacks excluded from this sample because the physical stack did not verify them.
        /// Callers that use the active call stacks after stitching must exclude these too.
        /// </summary>
        public IReadOnlyList<AsyncProfilerCallStack> RejectedUnterminatedCallStacks => m_rejectedUnterminatedCallStacks;

        /// <summary>Discards the previous sample's matching results, leaving alignment unverified.</summary>
        internal void Clear()
        {
            ProcessedCallStackCount = 0;
            HasConsistentPhysicalAlignment = false;
            UnresolvedV1CompletionCount = 0;
            UsesV2SynchronousLayout = false;
            FirstUnverifiedOpenCallStack = -1;
            FirstUnverifiedOpenCallStackReason = null;
            m_rejectedUnterminatedCallStacks.Clear();
        }

        /// <summary>Records call stacks the stitcher excluded from the final pass.</summary>
        internal void SetRejectedUnterminatedCallStacks(List<AsyncProfilerCallStack> rejected)
        {
            m_rejectedUnterminatedCallStacks.Clear();
            m_rejectedUnterminatedCallStacks.AddRange(rejected);
        }

        /// <summary>Copies the matching results when a standalone transform copies the associated frame list.</summary>
        internal AsyncProfilerCallStackStitchingState Copy()
        {
            var copy = new AsyncProfilerCallStackStitchingState
            {
                ProcessedCallStackCount = ProcessedCallStackCount,
                HasConsistentPhysicalAlignment = HasConsistentPhysicalAlignment,
                UnresolvedV1CompletionCount = UnresolvedV1CompletionCount,
                UsesV2SynchronousLayout = UsesV2SynchronousLayout,
                FirstUnverifiedOpenCallStack = FirstUnverifiedOpenCallStack,
                FirstUnverifiedOpenCallStackReason = FirstUnverifiedOpenCallStackReason,
            };
            copy.m_rejectedUnterminatedCallStacks.AddRange(m_rejectedUnterminatedCallStacks);
            return copy;
        }

        #region private
        private readonly List<AsyncProfilerCallStack> m_rejectedUnterminatedCallStacks = new List<AsyncProfilerCallStack>();
        #endregion
    }
}
