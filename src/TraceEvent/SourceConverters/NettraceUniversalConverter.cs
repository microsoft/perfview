using Microsoft.Diagnostics.Tracing.Etlx;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Parsers.Universal.Events;
using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace Microsoft.Diagnostics.Tracing.SourceConverters
{
    internal sealed class NettraceUniversalConverter
    {
        private const string DotnetJittedCodeMappingName = "/memfd:doublemapper";

        private List<KeyValuePair<TraceProcess, ProcessSymbolTraceData>> _dynamicSymbols = new List<KeyValuePair<TraceProcess, ProcessSymbolTraceData>>();
        private Dictionary<ulong, ProcessMappingMetadataTraceData> _mappingMetadata = new Dictionary<ulong, ProcessMappingMetadataTraceData>();
        private Dictionary<TraceProcess, ProcessMappingState> _mappingStates = new Dictionary<TraceProcess, ProcessMappingState>();
        private int _pendingExits;

        internal NettraceUniversalConverter()
        {
        }

        public static void RegisterParsers(TraceLog traceLog)
        {
            new UniversalEventsTraceEventParser(traceLog);
            new UniversalSystemTraceEventParser(traceLog);
        }

        public void BeforeProcess(TraceLog traceLog, TraceEventDispatcher source)
        {
            // Extract system page size for ELF RVA calculations.
            if (source is EventPipeEventSource eventPipeSource)
            {
                eventPipeSource.HeadersDeserialized += delegate ()
                {
                    traceLog.systemPageSize = eventPipeSource._systemPageSize;
                };
            }

            UniversalSystemTraceEventParser universalSystemParser = new UniversalSystemTraceEventParser(source);
            universalSystemParser.ExistingProcess += delegate (ProcessCreateTraceData data)
            {
                TraceProcess process = traceLog.Processes.GetOrCreateProcess(data.ProcessID, data.TimeStampQPC);
                process.UniversalProcessStart(data);
            };
            universalSystemParser.ProcessCreate += delegate (ProcessCreateTraceData data)
            {
                lock (traceLog.UniversalMappingSyncRoot)
                {
                    BeforeEvent(traceLog, data);
                    TraceProcess process = traceLog.Processes.GetOrCreateProcess(data.ProcessID, data.TimeStampQPC, isProcessStartEvent: true);
                    process.UniversalProcessStart(data);
                }
            };
            universalSystemParser.ProcessExit += delegate (EmptyTraceData data)
            {
                lock (traceLog.UniversalMappingSyncRoot)
                {
                    TraceProcess process = traceLog.Processes.GetOrCreateProcess(data.ProcessID, data.TimeStampQPC);
                    ProcessMappingState state = GetOrCreateMappingState(process);
                    CompleteExitBefore(traceLog, process, state, data.TimeStampQPC);
                    // Retain ownership until events at the exit timestamp have been processed.
                    if (state.PendingExitQPC == long.MaxValue)
                    {
                        _pendingExits++;
                    }
                    state.PendingExitQPC = data.TimeStampQPC;
                    if (traceLog.IsRealTime)
                    {
                        foreach (CodeAddressIndex index in process.unresolvedCodeAddresses)
                        {
                            MappingGeneration owner = state.FindNewestGenerationContaining(traceLog.CodeAddresses.Address(index));
                            if (owner?.ModuleFile != null)
                            {
                                traceLog.CodeAddresses.codeAddresses.UnderlyingArray[(int)index].SetModuleFileIndex(owner.ModuleFile);
                            }
                        }
                    }
                    process.UniversalProcessStop(data);
                }
            };
            universalSystemParser.ProcessMapping += delegate (ProcessMappingTraceData data)
            {
                lock (traceLog.UniversalMappingSyncRoot)
                {
                    TraceProcess process = traceLog.Processes.GetOrCreateProcess(data.ProcessID, data.TimeStampQPC);
                    ProcessMappingState state = GetOrCreateMappingState(process);
                    CompleteExitBefore(traceLog, process, state, data.TimeStampQPC);
                    MappingGeneration generation = new MappingGeneration(data.StartAddress, data.EndAddress);

                    // Code addresses seen so far in the range were seen before this mapping was loaded, so they belong to
                    // older mappings, or to no mapping at all (an unknown gap, e.g. before the first load).
                    SeparateCodeAddressesForMappingChange(traceLog, process, state, data.StartAddress, data.EndAddress, data.TimeStampQPC);
                    state.Generations.Add(generation);
                    // Ids are unique per process instance.
                    state.GenerationsById[data.Id] = generation;

                    string fileName = data.FileName;
                    if (!string.IsNullOrEmpty(fileName) && fileName.StartsWith(DotnetJittedCodeMappingName, StringComparison.Ordinal))
                    {
                        // Don't create a module for jitted code.
                        // These will be created for each jitted code symbol.
                        generation.ModuleLifetime = process.LoadedModules.RecordUniversalMapping(data.StartAddress, data.EndAddress,
                            data.TimeStampQPC, null, null);
                        return;
                    }

                    _mappingMetadata.TryGetValue(data.MetadataId, out ProcessMappingMetadataTraceData metadata);
                    generation.ModuleFile = process.LoadedModules.UniversalMapping(fileName, data.StartAddress, data.EndAddress,
                        data.TimeStampQPC, metadata, true, out TraceLoadedModule module, out TraceManagedModule managedModule, data.MetadataId);
                    generation.ModuleLifetime = process.LoadedModules.RecordUniversalMapping(data.StartAddress, data.EndAddress,
                        data.TimeStampQPC, module, managedModule);
                }
            };
            universalSystemParser.ProcessMappingUnload += delegate (ProcessMappingUnloadTraceData data)
            {
                lock (traceLog.UniversalMappingSyncRoot)
                {
                    TraceProcess process = traceLog.Processes.GetOrCreateProcess(data.ProcessID, data.TimeStampQPC);
                    if (!_mappingStates.TryGetValue(process, out ProcessMappingState state) ||
                        !state.GenerationsById.TryGetValue(data.Id, out MappingGeneration generation))
                    {
                        return;
                    }
                    CompleteExitBefore(traceLog, process, state, data.TimeStampQPC);
                    // Preserve the old ownership before removing any live pieces. Other mappings,
                    // including overlays, remain live and are not unloaded by this event.
                    foreach (KeyValuePair<ulong, ulong> range in generation.LiveRanges)
                    {
                        ulong start = Math.Max(range.Key, data.StartAddress);
                        ulong end = Math.Min(range.Value, data.EndAddress);
                        if (start <= end)
                        {
                            SeparateCodeAddressesForMappingChange(traceLog, process, state, start, end, data.TimeStampQPC);
                        }
                    }
                    generation.Unload(data.StartAddress, data.EndAddress);
                    generation.ModuleLifetime.Unload(data.StartAddress, data.EndAddress, data.TimeStampQPC);
                }
            };
            universalSystemParser.ProcessMappingMetadata += delegate (ProcessMappingMetadataTraceData data)
            {
                _mappingMetadata[data.Id] = (ProcessMappingMetadataTraceData)data.Clone();
            };
            universalSystemParser.ProcessSymbol += delegate (ProcessSymbolTraceData data)
            {
                TraceProcess process = traceLog.Processes.GetOrCreateProcess(data.ProcessID, data.TimeStampQPC);
                _dynamicSymbols.Add(new KeyValuePair<TraceProcess, ProcessSymbolTraceData>(process, (ProcessSymbolTraceData)data.Clone()));
            };

            UniversalEventsTraceEventParser universalEventsParser = new UniversalEventsTraceEventParser(source);
            universalEventsParser.cpu += delegate(SampleTraceData data)
            {
                TraceProcess process = traceLog.Processes.GetOrCreateProcess(data.ProcessID, data.TimeStampQPC);
                TraceThread thread = traceLog.Threads.GetOrCreateThread(data.ThreadID, data.TimeStampQPC, process);
                thread.cpuSamples++;
            };
        }

        private void CaptureCodeAddresses(TraceLog traceLog)
        {
            // The remaining code addresses belong to the newest still-live mapping that contains them.
            foreach (KeyValuePair<TraceProcess, ProcessMappingState> processState in _mappingStates)
            {
                ProcessMappingState state = processState.Value;
                CompleteExit(traceLog, processState.Key, state);
                if (state.Generations.Count == 0)
                {
                    continue;
                }
                CaptureRemainingCodeAddresses(traceLog, processState.Key, state);
                foreach (MappingGeneration generation in state.Generations)
                {
                    generation.CodeAddresses.Sort((x, y) => traceLog.CodeAddresses.Address(x).CompareTo(traceLog.CodeAddresses.Address(y)));
                }
            }
        }

        private static void CaptureRemainingCodeAddresses(TraceLog traceLog, TraceProcess process, ProcessMappingState state)
        {
            if (process.codeAddressesInProcess == null || process.unresolvedCodeAddresses.Count == 0)
            {
                return;
            }

            // Sweep sorted addresses through the live inclusive ranges.
            // The highest active generation is the visible overlay.
            var boundaries = new List<MappingBoundary>();
            for (int i = 0; i < state.Generations.Count; i++)
            {
                MappingGeneration generation = state.Generations[i];
                foreach (KeyValuePair<ulong, ulong> range in generation.LiveRanges)
                {
                    boundaries.Add(new MappingBoundary(range.Key, false, i));
                    boundaries.Add(new MappingBoundary(range.Value, true, i));
                }
            }
            boundaries.Sort((x, y) =>
            {
                int comparison = x.Address.CompareTo(y.Address);
                return comparison != 0 ? comparison : x.IsEnd.CompareTo(y.IsEnd);
            });

            process.unresolvedCodeAddresses.Sort((x, y) =>
                traceLog.CodeAddresses.Address(x).CompareTo(traceLog.CodeAddresses.Address(y)));
            process.unresolvedCodeAddressesIsSorted = true;
            var activeGenerations = new SortedSet<int>();
            int boundaryIndex = 0;
            int keep = 0;
            for (int i = 0; i < process.unresolvedCodeAddresses.Count; i++)
            {
                CodeAddressIndex index = process.unresolvedCodeAddresses[i];
                ulong address = traceLog.CodeAddresses.Address(index);
                while (boundaryIndex < boundaries.Count &&
                    (boundaries[boundaryIndex].Address < address ||
                     (boundaries[boundaryIndex].Address == address && !boundaries[boundaryIndex].IsEnd)))
                {
                    MappingBoundary boundary = boundaries[boundaryIndex++];
                    if (boundary.IsEnd)
                    {
                        activeGenerations.Remove(boundary.GenerationIndex);
                    }
                    else
                    {
                        activeGenerations.Add(boundary.GenerationIndex);
                    }
                }

                if (activeGenerations.Count != 0)
                {
                    state.Generations[activeGenerations.Max].CodeAddresses.Add(index);
                    process.codeAddressesInProcess.Remove(address);
                }
                else
                {
                    process.unresolvedCodeAddresses[keep++] = index;
                }
            }
            process.unresolvedCodeAddresses.Count = keep;
        }

        public void AfterProcess(TraceLog traceLog)
        {
            CaptureCodeAddresses(traceLog);
            foreach (KeyValuePair<TraceProcess, ProcessSymbolTraceData> processSymbol in _dynamicSymbols)
            {
                ProcessSymbolTraceData symbol = processSymbol.Value;
                if (_mappingStates.TryGetValue(processSymbol.Key, out ProcessMappingState state) &&
                    state.GenerationsById.TryGetValue(symbol.MappingId, out MappingGeneration generation))
                {
                    traceLog.CodeAddresses.AddUniversalDynamicSymbol(symbol, processSymbol.Key, generation.CodeAddresses, generation.ModuleFile);
                }
            }

            // Code addresses without a symbol resolve to the module of their own mapping (e.g. an unload placeholder),
            // not to another mapping that used the same addresses at a different time.
            foreach (ProcessMappingState state in _mappingStates.Values)
            {
                foreach (MappingGeneration generation in state.Generations)
                {
                    if (generation.ModuleFile == null)
                    {
                        continue;
                    }

                    foreach (CodeAddressIndex codeAddressIndex in generation.CodeAddresses)
                    {
                        if (traceLog.CodeAddresses.MethodIndex(codeAddressIndex) == MethodIndex.Invalid)
                        {
                            traceLog.CodeAddresses.codeAddresses.UnderlyingArray[(int)codeAddressIndex].SetModuleFileIndex(generation.ModuleFile);
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Called by TraceLog whenever a stack is associated with an event.
        /// </summary>
        internal void OnStackAddedToEvent(TraceProcess process, EventIndex eventIndex, long timeStampQPC, CallStackIndex callStackIndex,
            EventIndex blockingEventIndex = EventIndex.Invalid)
        {
            if (process == null)
            {
                return;
            }

            // Remember the stacks of the events at the latest timestamp, see SeparateCodeAddressesForMappingChange.
            var recent = new RecentStack(eventIndex, blockingEventIndex, callStackIndex);
            TraceLog log = process.Log;
            ProcessMappingState kernelState = null;
            if (process.ProcessID != 0 && !(log.rawEventSourceToConvert is EventPipeEventSource))
            {
                for (CallStackIndex cur = callStackIndex; cur >= 0; cur = log.CallStacks.Caller(cur))
                {
                    ulong address = log.CodeAddresses.Address(log.CallStacks.CodeAddressIndex(cur));
                    if (process.IsKernelAddress(address, log.pointerSize))
                    {
                        TraceProcess kernel = log.Processes.GetOrCreateProcess(0, log.sessionStartTimeQPC);
                        kernelState = GetOrCreateMappingState(kernel);
                        recent.Shared = new SharedRecentStack(callStackIndex);
                        break;
                    }
                }
            }
            RememberRecentStack(GetOrCreateMappingState(process), timeStampQPC, recent);
            if (kernelState != null)
            {
                RememberRecentStack(kernelState, timeStampQPC, recent);
            }
        }

        private static void RememberRecentStack(ProcessMappingState state, long timeStampQPC, RecentStack recent)
        {
            if (timeStampQPC < state.RecentStacksQPC)
            {
                return;
            }
            if (state.RecentStacksQPC != timeStampQPC)
            {
                state.RecentStacks.Clear();
                state.RecentStacksQPC = timeStampQPC;
            }
            state.RecentStacks.Add(recent);
        }

        internal void OnEventAddressAdded(TraceProcess process, long timeStampQPC, int index)
        {
            ProcessMappingState state = GetOrCreateMappingState(process);
            if (state.RecentAddressesQPC != timeStampQPC)
            {
                state.RecentAddresses.Clear();
                state.RecentAddressesQPC = timeStampQPC;
            }
            state.RecentAddresses.Add(index);
        }

        internal void OnNativeModuleLoad(TraceLog traceLog, TraceProcess process, ulong start, ulong end, long timeStampQPC)
        {
            if (!_mappingStates.TryGetValue(process, out ProcessMappingState state))
            {
                return;
            }
            RemoveRundownCandidates(traceLog, state, start, end);
            CompleteExitBefore(traceLog, process, state, timeStampQPC);
            foreach (MappingGeneration generation in state.Generations)
            {
                if (start <= generation.EndAddress && generation.StartAddress <= end)
                {
                    SeparateCodeAddressesForMappingChange(traceLog, process, state, start, end, timeStampQPC, allowNativeRundown: false);
                    break;
                }
            }
        }

        internal void OnNativeModuleUnload(TraceLog traceLog, TraceProcess process, ulong start, ulong end)
        {
            if (_mappingStates.TryGetValue(process, out ProcessMappingState state))
            {
                RemoveRundownCandidates(traceLog, state, start, end);
            }
        }

        internal void OnNativeModuleRundown(TraceLog traceLog, TraceProcess process, ulong start, ulong end, TraceModuleFile module)
        {
            if (traceLog.IsRealTime || !_mappingStates.TryGetValue(process, out ProcessMappingState state))
            {
                return;
            }
            for (int i = state.NativeRundownCandidates.Count - 1; i >= 0; --i)
            {
                CodeAddressIndex index = state.NativeRundownCandidates[i];
                ulong address = traceLog.CodeAddresses.Address(index);
                if (start <= address && address <= end)
                {
                    traceLog.CodeAddresses.codeAddresses.UnderlyingArray[(int)index].SetModuleFileIndex(module);
                    state.NativeRundownCandidates.RemoveAt(i);
                }
            }
        }

        private static void RemoveRundownCandidates(TraceLog traceLog, ProcessMappingState state, ulong start, ulong end)
        {
            state.NativeRundownCandidates.RemoveAll(index =>
            {
                ulong address = traceLog.CodeAddresses.Address(index);
                return start <= address && address <= end;
            });
        }

        internal void OnIncompleteStackFragment(TraceLog traceLog, TraceLog.IncompleteStack stack, bool userFragment = false)
        {
            bool sawProcess = false, sawKernel = false;
            if (userFragment)
            {
                for (CallStackIndex cur = stack.UserModeStackIndex; cur >= 0; cur = traceLog.CallStacks.Caller(cur))
                {
                    RememberIncompleteStack(traceLog, stack, traceLog.CallStacks.CodeAddressIndex(cur), true, ref sawProcess, ref sawKernel);
                }
            }
            else
            {
                foreach (CodeAddressIndex index in stack.KernelStackFrames)
                {
                    RememberIncompleteStack(traceLog, stack, index, false, ref sawProcess, ref sawKernel);
                }
            }
        }

        private void RememberIncompleteStack(TraceLog traceLog, TraceLog.IncompleteStack stack, CodeAddressIndex index,
            bool userFragment, ref bool sawProcess, ref bool sawKernel)
        {
            TraceProcess process = stack.Thread.Process;
            TraceProcess owner = traceLog.CodeAddresses.ProcessForAddress(process, traceLog.CodeAddresses.Address(index));
            bool isKernel = owner != process;
            if (isKernel ? sawKernel : sawProcess)
            {
                return;
            }
            if (isKernel) { sawKernel = true; }
            else { sawProcess = true; }
            ProcessMappingState state = GetOrCreateMappingState(owner);
            if (stack.EventTimeStampQPC > state.RecentIncompleteStacksQPC)
            {
                state.RecentIncompleteStacks.Clear();
                state.RecentIncompleteStacksQPC = stack.EventTimeStampQPC;
            }
            if (stack.EventTimeStampQPC == state.RecentIncompleteStacksQPC)
            {
                state.RecentIncompleteStacks.Add(new PendingStack(stack, userFragment));
            }
        }

        internal void BeforeEvent(TraceLog traceLog, TraceEvent data)
        {
            if (_pendingExits == 0)
            {
                return;
            }
            TraceProcess process = traceLog.Processes.GetProcess(data.ProcessID, data.TimeStampQPC);
            if (process != null && _mappingStates.TryGetValue(process, out ProcessMappingState state))
            {
                CompleteExitBefore(traceLog, process, state, data.TimeStampQPC);
            }
        }

        private void CompleteExitBefore(TraceLog traceLog, TraceProcess process, ProcessMappingState state, long timeStampQPC)
        {
            if (state.PendingExitQPC < timeStampQPC)
            {
                CompleteExit(traceLog, process, state);
            }
        }

        private void CompleteExit(TraceLog traceLog, TraceProcess process, ProcessMappingState state)
        {
            if (state.PendingExitQPC == long.MaxValue)
            {
                return;
            }
            foreach (MappingGeneration generation in state.Generations)
            {
                generation.ModuleLifetime.Unload(0, ulong.MaxValue, state.PendingExitQPC, afterSamples: true);
                foreach (KeyValuePair<ulong, ulong> range in generation.LiveRanges)
                {
                    SeparateCodeAddressesForMappingChange(traceLog, process, state, range.Key, range.Value, state.PendingExitQPC, false);
                }
                generation.LiveRanges.Clear();
            }
            state.PendingExitQPC = long.MaxValue;
            _pendingExits--;
        }

        internal void ClearRecentStacks()
        {
            foreach (ProcessMappingState state in _mappingStates.Values)
            {
                state.RecentStacks.Clear();
                state.RecentStacksQPC = long.MinValue;
                state.RecentAddresses.Clear();
                state.RecentAddressesQPC = long.MinValue;
                state.RecentIncompleteStacks.Clear();
                state.RecentIncompleteStacksQPC = long.MinValue;
            }
        }

        internal bool HasLiveMapping(TraceProcess process, ulong address)
        {
            return _mappingStates.TryGetValue(process, out ProcessMappingState state) &&
                state.FindNewestGenerationContaining(address) != null;
        }

        /// <summary>
        /// Preserve the ownership of samples seen before a mapping change. Later samples get fresh code addresses,
        /// allowing overlays and partial unloads to change ownership independently at each address.
        /// </summary>
        private static void SeparateCodeAddressesForMappingChange(TraceLog traceLog, TraceProcess process, ProcessMappingState state,
            ulong startAddress, ulong endAddress, long mappingTimeStampQPC, bool moveSameTimeSamples = true, bool allowNativeRundown = true)
        {
            var taken = new List<CodeAddressIndex>();
            traceLog.CodeAddresses.TakeUnresolvedCodeAddressesInRange(process, startAddress, endAddress, taken);
            if (taken.Count == 0)
            {
                return;
            }

            foreach (CodeAddressIndex codeAddressIndex in taken)
            {
                if (traceLog.IsRealTime)
                {
                    // This index belongs to the old timeline, including an unmapped gap.
                    traceLog.CodeAddresses.codeAddresses.UnderlyingArray[(int)codeAddressIndex].skipLiveImageLookup = true;
                }
                MappingGeneration owner = state.FindNewestGenerationContaining(traceLog.CodeAddresses.Address(codeAddressIndex));
                if (owner != null)
                {
                    if (!traceLog.IsRealTime)
                    {
                        owner.CodeAddresses.Add(codeAddressIndex);
                    }
                    else if (owner.ModuleFile != null)
                    {
                        traceLog.CodeAddresses.codeAddresses.UnderlyingArray[(int)codeAddressIndex].SetModuleFileIndex(owner.ModuleFile);
                    }
                }
                else
                {
                    TraceLoadedModule native = process.LoadedModules.GetLegacyModuleContainingAddress(
                        traceLog.CodeAddresses.Address(codeAddressIndex), mappingTimeStampQPC);
                    if (native != null)
                    {
                        traceLog.CodeAddresses.codeAddresses.UnderlyingArray[(int)codeAddressIndex].SetModuleFileIndex(native.ModuleFile);
                    }
                    else if (!traceLog.IsRealTime && allowNativeRundown &&
                        !process.LoadedModules.HasEverLoadedLegacyModuleContainingAddress(traceLog.CodeAddresses.Address(codeAddressIndex)))
                    {
                        // Only session-start rundown can resolve this gap; intervening native transitions invalidate it.
                        state.NativeRundownCandidates.Add(codeAddressIndex);
                    }
                }
            }

            // A mapping change governs samples at its timestamp, even if they were written before it.
            // Move their stacks to fresh code addresses so they resolve against the updated live mappings.
            if (moveSameTimeSamples)
            {
                var takenSet = new HashSet<CodeAddressIndex>(taken);
                if (mappingTimeStampQPC <= state.RecentStacksQPC)
                {
                    for (int i = 0; i < state.RecentStacks.Count; i++)
                    {
                        RecentStack recent = state.RecentStacks[i];
                        bool affected = false;
                        for (CallStackIndex cur = recent.StackIndex; cur >= 0; cur = traceLog.CallStacks.Caller(cur))
                        {
                            if (takenSet.Contains(traceLog.CallStacks.CodeAddressIndex(cur)))
                            {
                                affected = true;
                                break;
                            }
                        }
                        if (!affected || !traceLog.HasStackForEvent(recent.EventIndex, recent.StackIndex))
                        {
                            continue;
                        }
                        CallStackIndex newStack = traceLog.CallStacks.ReplaceTakenCodeAddresses(recent.StackIndex, process, takenSet);
                        if (newStack != recent.StackIndex)
                        {
                            if (traceLog.ReplaceStackForEvent(recent.EventIndex, recent.BlockingEventIndex, recent.StackIndex, newStack))
                            {
                                recent.StackIndex = newStack;
                                state.RecentStacks[i] = recent;
                            }
                        }
                    }
                }
                if (mappingTimeStampQPC <= state.RecentAddressesQPC)
                {
                    foreach (int index in state.RecentAddresses)
                    {
                        traceLog.ReplaceEventCodeAddress(index, process, takenSet);
                    }
                }
                if (mappingTimeStampQPC <= state.RecentIncompleteStacksQPC)
                {
                    foreach (PendingStack pending in state.RecentIncompleteStacks)
                    {
                        if (!pending.Stack.IsDead && pending.Stack.EventIndex == pending.EventIndex &&
                            pending.Stack.EventTimeStampQPC == pending.TimeStampQPC)
                        {
                            if (pending.IsUserFragment)
                            {
                                if (!pending.Stack.HasEmittedStack)
                                {
                                    pending.Stack.ReplaceTakenUserFrames(traceLog, process, takenSet);
                                }
                            }
                            else
                            {
                                pending.Stack.ReplaceTakenKernelFrames(traceLog, process, takenSet);
                            }
                        }
                    }
                }
            }
        }

        private ProcessMappingState GetOrCreateMappingState(TraceProcess process)
        {
            if (!_mappingStates.TryGetValue(process, out ProcessMappingState state))
            {
                state = new ProcessMappingState();
                _mappingStates[process] = state;
            }
            return state;
        }

        /// <summary>
        /// One ProcessMapping event in a process.  The same address range can be mapped multiple times over the
        /// lifetime of a process (e.g. BPF programs are loaded, unloaded and replaced), and each mapping only
        /// applies to the code addresses that were seen while it was the current mapping for the address.
        /// </summary>
        private sealed class MappingGeneration
        {
            public MappingGeneration(ulong startAddress, ulong endAddress)
            {
                StartAddress = startAddress;
                EndAddress = endAddress;
                if (startAddress <= endAddress)
                {
                    LiveRanges.Add(new KeyValuePair<ulong, ulong>(startAddress, endAddress));
                }
            }

            public bool Contains(ulong address)
            {
                foreach (KeyValuePair<ulong, ulong> range in LiveRanges)
                {
                    if (range.Key <= address && address <= range.Value)
                    {
                        return true;
                    }
                }
                return false;
            }

            public void Unload(ulong start, ulong end)
            {
                if (end < start)
                {
                    return;
                }
                for (int i = LiveRanges.Count - 1; i >= 0; --i)
                {
                    KeyValuePair<ulong, ulong> range = LiveRanges[i];
                    if (end < range.Key || range.Value < start)
                    {
                        continue;
                    }
                    LiveRanges.RemoveAt(i);
                    if (end < range.Value)
                    {
                        LiveRanges.Insert(i, new KeyValuePair<ulong, ulong>(end + 1, range.Value));
                    }
                    if (range.Key < start)
                    {
                        LiveRanges.Insert(i, new KeyValuePair<ulong, ulong>(range.Key, start - 1));
                    }
                }
            }

            public TraceModuleFile ModuleFile;              // Null for jitted code mappings.
            public readonly ulong StartAddress;
            public readonly ulong EndAddress;
            public TraceLoadedModules.UniversalMappingLifetime ModuleLifetime;
            public readonly List<CodeAddressIndex> CodeAddresses = new List<CodeAddressIndex>();
            public readonly List<KeyValuePair<ulong, ulong>> LiveRanges = new List<KeyValuePair<ulong, ulong>>();
        }

        private struct RecentStack
        {
            public RecentStack(EventIndex eventIndex, EventIndex blockingEventIndex, CallStackIndex stackIndex)
            {
                EventIndex = eventIndex;
                BlockingEventIndex = blockingEventIndex;
                _stackIndex = stackIndex;
                Shared = null;
            }

            public readonly EventIndex EventIndex;
            public readonly EventIndex BlockingEventIndex;
            public CallStackIndex StackIndex
            {
                get => Shared == null ? _stackIndex : Shared.StackIndex;
                set
                {
                    if (Shared == null) { _stackIndex = value; }
                    else { Shared.StackIndex = value; }
                }
            }
            public SharedRecentStack Shared;
            private CallStackIndex _stackIndex;
        }

        private sealed class SharedRecentStack
        {
            public SharedRecentStack(CallStackIndex stackIndex) { StackIndex = stackIndex; }
            public CallStackIndex StackIndex;
        }

        private readonly struct PendingStack
        {
            public PendingStack(TraceLog.IncompleteStack stack, bool isUserFragment)
            {
                Stack = stack;
                EventIndex = stack.EventIndex;
                TimeStampQPC = stack.EventTimeStampQPC;
                IsUserFragment = isUserFragment;
            }

            public readonly TraceLog.IncompleteStack Stack;
            public readonly EventIndex EventIndex;
            public readonly long TimeStampQPC;
            public readonly bool IsUserFragment;
        }

        private struct MappingBoundary
        {
            public MappingBoundary(ulong address, bool isEnd, int generationIndex)
            {
                Address = address;
                IsEnd = isEnd;
                GenerationIndex = generationIndex;
            }

            public readonly ulong Address;
            public readonly bool IsEnd;
            public readonly int GenerationIndex;
        }

        private sealed class ProcessMappingState
        {
            public MappingGeneration FindNewestGenerationContaining(ulong address)
            {
                for (int i = Generations.Count - 1; 0 <= i; --i)
                {
                    if (Generations[i].Contains(address))
                    {
                        return Generations[i];
                    }
                }
                return null;
            }

            public readonly List<MappingGeneration> Generations = new List<MappingGeneration>();     // In event order.
            public readonly Dictionary<ulong, MappingGeneration> GenerationsById = new Dictionary<ulong, MappingGeneration>();
            public readonly List<CodeAddressIndex> NativeRundownCandidates = new List<CodeAddressIndex>();
            public long PendingExitQPC = long.MaxValue;
            public long RecentStacksQPC = long.MinValue;
            public readonly List<RecentStack> RecentStacks = new List<RecentStack>();    // Stacks of events at RecentStacksQPC.
            public long RecentAddressesQPC = long.MinValue;
            public readonly List<int> RecentAddresses = new List<int>();
            public long RecentIncompleteStacksQPC = long.MinValue;
            public readonly List<PendingStack> RecentIncompleteStacks = new List<PendingStack>();
        }

        /// <summary>
        /// Regular expression for parsing dotnet jitted symbol names from universal traces.
        /// Format: "returnType [module] Namespace.Class::Method(args...)[OptimizationLevel]"
        /// The return type can be multi-word (e.g., "instance void", "valuetype [Type]Type").
        /// </summary>
        private static readonly Regex s_jittedSymbolRegex =
            new Regex(@"^(?<returnType>.+?)\s+\[(?<module>[^\]]+)\]\s+(?<methodSignature>.+?)\[(?<optimizationLevel>[^\]]+)\]$",
                RegexOptions.Compiled);

        /// <summary>
        /// Parses a dotnet jitted symbol name from universal traces with format: "returnType [module] Namespace.Class::Method(args...)[OptimizationLevel]"
        /// and returns the module name and method signature.
        /// </summary>
        internal static (string moduleName, string methodSignature)? ParseDotnetJittedSymbolName(string symbolName)
        {
            if (!string.IsNullOrEmpty(symbolName))
            {
                var match = s_jittedSymbolRegex.Match(symbolName);

                if (match.Success)
                {
                    string module = match.Groups["module"].Value;
                    string methodSignature = match.Groups["methodSignature"].Value.Trim();
                    return (module, methodSignature);
                }
            }

            return null;
        }
    }
}
