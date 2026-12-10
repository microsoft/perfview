using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using FastSerialization;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Etlx;
using Microsoft.Diagnostics.Tracing.EventPipe;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Parsers.Kernel;
using Microsoft.Diagnostics.Tracing.SourceConverters;
using Xunit;
using Xunit.Abstractions;

namespace TraceEventTests
{
    /// <summary>
    /// Regression tests for time-scoped Universal ProcessMapping / ProcessSymbol events (microsoft/one-collect#339).
    ///
    /// Dynamically generated code (e.g. BPF JIT programs) can be unloaded and its address range reused by a
    /// different program within the same process.  Producers describe this with a new ProcessMapping for each
    /// generation, plus a "tombstone" mapping (vmlinux) over the range when it is unloaded.  Mappings are live
    /// over [load, unload).  Each sample must resolve against the mapping that was current at its timestamp,
    /// rather than whichever symbol was first seen for that address.
    /// </summary>
    public class TimeScopedMappingTests : TestBase
    {
        private static readonly Guid UniversalSystemProviderGuid = new Guid("8c107b6c-79f8-5231-4de6-2a0e20a3f562");
        private static readonly Guid UniversalEventsProviderGuid = new Guid("bc5e5d63-9799-5873-33d9-fba8316cef71");
        private static readonly Guid AddressEventProviderGuid = new Guid("5a8d10fd-0445-4776-867c-3474d34265d1");

        private const int ProcessCreateMetadataId = 1;
        private const int ProcessMappingMetadataId = 2;
        private const int ProcessSymbolMetadataId = 3;
        private const int CpuSampleMetadataId = 4;

        private const int ProcessCreateEventId = 1;
        private const int ProcessMappingEventId = 3;
        private const int ProcessSymbolEventId = 4;
        private const int CpuSampleEventId = 1;

        // Process 10 sees address reuse.  Process 20 only ever sees program A at the same addresses.
        private const int ReusePid = 10;
        private const int OtherPid = 20;
        private const long ReuseThreadIndex = 1;
        private const long OtherThreadIndex = 2;

        // Program A occupies [Base, Base + 0xff] (inclusive), program B the shorter [Base, Base + 0x7f].
        private const ulong Base = 0xffffffffc0001000;
        private const ulong KernelStart = 0xffff800000000000;

        public TimeScopedMappingTests(ITestOutputHelper output)
            : base(output)
        {
        }

        /// <summary>
        /// Each sample resolves against the mapping current at its own timestamp, whether the producer writes
        /// mappings before samples at equal timestamps (current one-collect) or after them (older producers).
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void SamplesResolveAgainstMappingCurrentAtTheirTime(bool mappingsBeforeSamplesAtSameTime)
        {
            byte[] nettrace = BuildNettrace(mappingsBeforeSamplesAtSameTime);
            List<(int pid, long time, ulong address, string method, string module)> samples = GetLeafFrames(nettrace);

            // Before the first load: no symbol, whether or not an earlier mapping (the kernel) covers the address.
            AssertSample(samples, ReusePid, 150, Base + 0x40, null);
            AssertSample(samples, OtherPid, 150, Base + 0x40, null);

            // Program A, including its exact load time and its inclusive last byte, but not the byte after it.
            AssertSample(samples, ReusePid, 200, Base, "progA");
            AssertSample(samples, ReusePid, 300, Base + 0xff, "progA");
            AssertSample(samples, ReusePid, 300, Base + 0x100, null);

            // A is unloaded at 400: samples at and after the unload belong to the tombstone (an unknown gap).
            AssertSample(samples, ReusePid, 400, Base + 0x40, null, "vmlinux");
            AssertSample(samples, ReusePid, 500, Base + 0x40, null, "vmlinux");

            // Program B reuses the range from 600, including at its exact load time.
            AssertSample(samples, ReusePid, 600, Base + 0x40, "progB");

            // A's old tail beyond the end of B is still the tombstone, not A.
            AssertSample(samples, ReusePid, 700, Base + 0x80, null, "vmlinux");

            // Another process that only loaded A at the same addresses is unaffected.
            AssertSample(samples, OtherPid, 700, Base + 0x40, "progA");
            AssertSample(samples, OtherPid, 700, Base + 0x80, "progA");
        }

        /// <summary>
        /// Explicit unloads remove only the named mapping's intersection, preserving overlays and surviving pieces.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void ExplicitUnloadsPreserveLivePiecesAndProcessIsolation(bool mappingsBeforeSamplesAtSameTime)
        {
            var samples = GetLeafFrames(BuildLifecycleNettrace(mappingsBeforeSamplesAtSameTime));
            AssertSample(samples, ReusePid, 300, Base, "A");
            AssertSample(samples, ReusePid, 300, Base + 0x40, "B");
            AssertSample(samples, ReusePid, 300, Base + 0x80, "A");
            AssertSample(samples, ReusePid, 399, Base + 0x50, "B");
            AssertSample(samples, ReusePid, 400, Base + 0x4f, "B");
            AssertSample(samples, ReusePid, 400, Base + 0x50, "A");
            AssertSample(samples, ReusePid, 400, Base + 0x5f, "A");
            AssertSample(samples, ReusePid, 400, Base + 0x60, "B");
            AssertSample(samples, ReusePid, 450, Base, null, "");
            AssertSample(samples, ReusePid, 450, Base + 0x40, "B");
            AssertSample(samples, ReusePid, 450, Base + 0x50, null, "");
            AssertSample(samples, ReusePid, 500, Base + 0x40, null, "");
            AssertSample(samples, ReusePid, 600, Base + 0x40, "C");
            AssertSample(samples, ReusePid, 650, Base + 0x40, "replacement");
            AssertSample(samples, ReusePid, 700, Base + 0x40, null, "");
            AssertSample(samples, ReusePid, 800, Base + 0x40, "D");
            AssertSample(samples, ReusePid, 850, Base + 0x40, null, "");
            AssertSample(samples, ReusePid, 950, Base + 0x40, "new-process");
            AssertSample(samples, OtherPid, 950, Base + 0x40, "other-process");
            AssertSample(samples, 30, 400, ulong.MaxValue - 1, "last-byte");
            AssertSample(samples, 30, 399, ulong.MaxValue, "last-byte");
            AssertSample(samples, 30, 400, ulong.MaxValue, null, "");
        }

        [Fact]
        public void BufferedSampleAtSortedProcessExitRetainsMapping()
        {
            var samples = GetLeafFrames(BuildLifecycleNettrace(true, sortedExit: true));
            AssertSample(samples, ReusePid, 800, Base + 0x40, "D");
            AssertSample(samples, ReusePid, 850, Base + 0x40, null, "");
        }

        [Fact]
        public void BufferedUnloadAtSortedExitUpdatesPersistedMapping()
        {
            byte[] trace = BuildLifecycleNettrace(true, distinctModules: true, sortedExit: true, unloadAtExit: true);
            var samples = GetLeafFrames(trace);
            AssertSample(samples, ReusePid, 800, Base + 0x40, "D");
            AssertSample(samples, ReusePid, 800, Base + 0x50, null, "");

            using (var stream = new MemoryStream(trace))
            using (var etlx = new MemoryStream())
            {
                TraceLog.CreateFromEventPipeEventSources(new EventPipeEventSource(stream),
                    new IOStreamStreamWriter(etlx, SerializationSettings.Default, leaveOpen: true), null);
                etlx.Position = 0;
                using (var log = new TraceLog(etlx))
                {
                    var modules = log.Processes.GetProcess(ReusePid, 799).LoadedModules;
                    Assert.NotNull(modules.GetModuleContainingAddress(Base + 0x40, 799));
                    Assert.Null(modules.GetModuleContainingAddress(Base + 0x50, 799));
                }
            }
        }

        [Fact]
        public void SameTimestampPidReuseKeepsBothProcessInstances()
        {
            var samples = GetLeafFrames(BuildLifecycleNettrace(true, reuseAtExit: true, reuseThreadId: true));
            AssertSample(samples, ReusePid, 800, Base + 0x40, "D");
            AssertSample(samples, ReusePid, 800, Base + 0x50, "new-process");
            AssertSample(samples, ReusePid, 950, Base + 0x40, "new-process");
        }

        [Fact]
        public void ReopenedThreadHistoryPreservesInferredProcessReuseBoundary()
        {
            using (var stream = new MemoryStream(BuildLifecycleNettrace(true, reuseAtExit: true,
                reuseThreadId: true, includeSampleBeforeExit: true)))
            using (var etlx = new MemoryStream())
            {
                TraceLog.CreateFromEventPipeEventSources(new EventPipeEventSource(stream),
                    new IOStreamStreamWriter(etlx, SerializationSettings.Default, leaveOpen: true), null);
                etlx.Position = 0;
                using (var log = new TraceLog(etlx))
                {
                    var oldProcess = log.Processes.GetProcess(ReusePid, 799);
                    var newProcess = log.Processes.GetProcess(ReusePid, 950);
                    Assert.NotSame(oldProcess, newProcess);
                    var found = new HashSet<long>();
                    foreach (TraceEvent data in log.Events)
                    {
                        if (data.ProcessID == ReusePid && (data.TimeStampQPC == 799 || data.TimeStampQPC == 950))
                        {
                            Assert.Same(data.TimeStampQPC == 799 ? oldProcess : newProcess, data.Thread().Process);
                            found.Add(data.TimeStampQPC);
                        }
                    }
                    Assert.Equal(2, found.Count);
                }
            }
        }

        [Fact]
        public void ReusedPathAndAddressPreserveGenerationSymbolMetadata()
        {
            using (var stream = new MemoryStream(BuildLifecycleNettrace(true, includeSymbolMetadata: true)))
            using (var etlx = new MemoryStream())
            {
                TraceLog.CreateFromEventPipeEventSources(new EventPipeEventSource(stream),
                    new IOStreamStreamWriter(etlx, SerializationSettings.Default, leaveOpen: true), null);
                etlx.Position = 0;
                using (var log = new TraceLog(etlx))
                {
                    var modules = log.Processes.GetProcess(ReusePid, 299).LoadedModules;
                    var oldFile = modules.GetModuleContainingAddress(Base, 199).ModuleFile;
                    var newFile = modules.GetModuleContainingAddress(Base, 749).ModuleFile;
                    Assert.NotEqual(oldFile.ModuleFileIndex, newFile.ModuleFileIndex);
                    Assert.Equal("aaaaaaaa", oldFile.ElfInfo.BuildId);
                    Assert.Equal("bbbbbbbb", newFile.ElfInfo.BuildId);
                    Assert.Null(modules.GetModuleContainingAddress(Base, 649).ModuleFile.ElfInfo);
                    var legacyFile = log.ModuleFiles.GetOrCreateModuleFile(oldFile.FilePath, oldFile.ImageBase);
                    Assert.NotEqual(oldFile.ModuleFileIndex, legacyFile.ModuleFileIndex);
                    Assert.NotEqual(newFile.ModuleFileIndex, legacyFile.ModuleFileIndex);
                    Assert.Equal("aaaaaaaa", oldFile.ElfInfo.BuildId);
                }
            }
        }

        [Fact]
        public void InvalidTimelineCountIsRejectedWithoutAllocatingDeclaredCapacity()
        {
            using (var stream = new MemoryStream())
            {
                using (var serializer = new Serializer(new IOStreamStreamWriter(stream, SerializationSettings.Default, leaveOpen: true),
                    new OversizedTimeline())) { }
                stream.Position = 0;
                using (var deserializer = new Deserializer(new PinnedStreamReader(stream, SerializationSettings.Default), "test"))
                {
                    deserializer.RegisterFactory(typeof(OversizedTimeline), () => new OversizedTimeline());
                    Assert.Throws<InvalidDataException>(() => deserializer.ReadObject());
                }
            }
        }

        private sealed class OversizedTimeline : IFastSerializable
        {
            void IFastSerializable.ToStream(Serializer serializer)
            {
                serializer.Write((IFastSerializable)null);
                serializer.Write(0);
                serializer.WriteTagged(1);
                serializer.WriteTagged(int.MaxValue);
            }

            void IFastSerializable.FromStream(Deserializer deserializer)
            {
                ((IFastSerializable)new TraceLoadedModules(null)).FromStream(deserializer);
            }
        }

        [Fact]
        public void SameTimestampLoadPrecedesItsPartialAndFullUnloads()
        {
            var samples = GetLeafFrames(BuildLifecycleNettrace(true, includeSameTimeUnloads: true));
            AssertSample(samples, ReusePid, 675, Base + 0x40, "same-tick");
            AssertSample(samples, ReusePid, 675, Base + 0x50, "replacement");
            AssertSample(samples, ReusePid, 675, Base + 0x80, "replacement");
        }

        [Fact]
        public void RepeatedPartialUnloadsRetainHistoricalSegments()
        {
            var lifetime = new TraceLoadedModules.UniversalMappingLifetime(null, null);
            lifetime.AddSegment(new TraceLoadedModules.UniversalMappingSegment(0, 32, 1, long.MaxValue, false));
            for (int i = 0; i < 32; i++)
            {
                lifetime.Unload((ulong)i, (ulong)i, i + 2);
                Assert.True(lifetime.Contains((ulong)i, i + 1));
                Assert.False(lifetime.Contains((ulong)i, i + 2));
                Assert.True(lifetime.Contains((ulong)i + 1, i + 2));
            }
            lifetime.Unload(32, 32, 34);
            Assert.False(lifetime.IsLive(34));
            Assert.True(lifetime.Contains(0, 1));
        }

        [Fact]
        public void DeferredModulesRetainOrderingAndOverlapAcrossMaterialization()
        {
            using (var log = (TraceLog)Activator.CreateInstance(typeof(TraceLog), nonPublic: true))
            {
                var modules = log.Processes.GetOrCreateProcess(10, 1).LoadedModules;

                void Add(string name, ulong start, ulong end, long time, out TraceLoadedModule module, out TraceManagedModule managed)
                {
                    modules.UniversalMapping(name, start, end, time, null, true, out module, out managed);
                    modules.RecordUniversalMapping(start, end, time, module, managed);
                }

                Add("wide", Base, Base + 0xfff, 10, out var wide, out var wideManaged);
                Add("short", Base + 0x800, Base + 0x81f, 20, out var shortModule, out var shortManaged);
                Add("second", Base, Base + 0xfff, 30, out var second, out var secondManaged);

                Assert.Equal(new TraceLoadedModule[] { wide, second, wideManaged, secondManaged, shortModule, shortManaged }, modules);
                Assert.Same(secondManaged, modules.FindModuleAndIndexContainingAddress(Base + 0x900, 40, out _));

                Add("third", Base, Base + 0xfff, 50, out var third, out var thirdManaged);
                Assert.Same(thirdManaged, modules.FindModuleAndIndexContainingAddress(Base + 0x900, 60, out _));
                Assert.Equal(new TraceLoadedModule[] { wide, second, third, wideManaged, secondManaged, thirdManaged, shortModule, shortManaged }, modules);
            }
        }

        [Fact]
        public void DeferredWideMappingRemainsVisibleAcrossInterveningModules()
        {
            using (var log = (TraceLog)Activator.CreateInstance(typeof(TraceLog), nonPublic: true))
            {
                var process = log.Processes.GetOrCreateProcess(10, 1);
                var modules = process.LoadedModules;
                var insert = typeof(TraceLoadedModules).GetMethod("InsertAndSetOverlap",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                for (int i = 1; i <= 2; i++)
                {
                    ulong address = Base + (ulong)i * 0x100;
                    var file = log.ModuleFiles.GetOrCreateModuleFile("legacy" + i, address);
                    file.imageSize = 0x10;
                    insert.Invoke(modules, new object[] { i - 1, new TraceLoadedModule(process, file, address) });
                }
                modules.UniversalMapping("wide", Base, Base + 0xfff, 2, null, true, out var wide, out var managed);
                modules.RecordUniversalMapping(Base, Base + 0xfff, 2, wide, managed);

                Assert.Same(managed, modules.FindModuleAndIndexContainingAddress(Base + 0x300, 3, out _));
            }
        }

        [Fact]
        public void FilenameMissDoesNotMaterializePendingUniversalModules()
        {
            using (var log = (TraceLog)Activator.CreateInstance(typeof(TraceLog), nonPublic: true))
            {
                var modules = log.Processes.GetOrCreateProcess(10, 1).LoadedModules;
                modules.UniversalMapping("universal", Base, Base + 0xff, 2, null, true, out var module, out var managed);
                modules.RecordUniversalMapping(Base, Base + 0xff, 2, module, managed);
                var pendingField = typeof(TraceLoadedModules).GetField("pendingUniversalModules",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                Assert.Null(modules.GetLoadedModule("missing", 3));
                Assert.Equal(2, ((System.Collections.ICollection)pendingField.GetValue(modules)).Count);
            }
        }

        [Fact]
        public void UniversalAndLegacyModuleFilesDoNotShareMetadata()
        {
            using (var log = (TraceLog)Activator.CreateInstance(typeof(TraceLog), nonPublic: true))
            {
                var modules = log.Processes.GetOrCreateProcess(10, 1).LoadedModules;
                var universal = modules.UniversalMapping("shared.so", Base, Base + 0xff, 2, null, true,
                    out var module, out var managed);
                modules.RecordUniversalMapping(Base, Base + 0xff, 2, module, managed);
                var legacy = log.ModuleFiles.GetOrCreateModuleFile("shared.so", Base);
                legacy.timeDateStamp = 42;
                Assert.NotSame(universal, legacy);
                Assert.Equal(0, universal.timeDateStamp);
                Assert.Same(legacy, log.ModuleFiles.GetOrCreateModuleFile("shared.so", Base));
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void UniversalMappingDoesNotShadowClrModuleId(bool universalExpired)
        {
            using (var log = (TraceLog)Activator.CreateInstance(typeof(TraceLog), nonPublic: true))
            {
                var modules = log.Processes.GetOrCreateProcess(10, 1).LoadedModules;
                var clr = modules.GetOrCreateManagedModule(0x12345000, 1);
                modules.UniversalMapping("universal", 0x12345000, 0x123450ff, 2, null, true,
                    out var module, out var managed);
                modules.RecordUniversalMapping(0x12345000, 0x123450ff, 2, module, managed);
                if (universalExpired)
                {
                    managed.unloadTimeQPC = 3;
                }
                Assert.Same(clr, modules.GetOrCreateManagedModule(0x12345000, 4));
                modules.UniversalMapping("other", 0x45670000, 0x456700ff, 2, null, true,
                    out var other, out var otherManaged);
                modules.RecordUniversalMapping(0x45670000, 0x456700ff, 2, other, otherManaged);
                var newlyTrackedClr = modules.GetOrCreateManagedModule(0x45670000, 4);
                Assert.NotSame(otherManaged, newlyTrackedClr);
                Assert.Same(newlyTrackedClr, modules.GetOrCreateManagedModule(0x45670000, 4));
            }
        }

        [Fact]
        public unsafe void NativeImageLoadDoesNotMutateUniversalModule()
        {
            using (var log = (TraceLog)Activator.CreateInstance(typeof(TraceLog), nonPublic: true))
            {
                log._QPCFreq = 1000;
                log.sessionStartTimeQPC = 1;
                log._syncTimeQPC = 1;
                log._syncTimeUTC = DateTime.UtcNow;
                var modules = log.Processes.GetOrCreateProcess(10, 1).LoadedModules;
                var universal = modules.UniversalMapping("shared.so", Base, Base + 0xff, 2, null, true,
                    out var module, out var managed);
                modules.RecordUniversalMapping(Base, Base + 0xff, 2, module, managed);
                foreach (var _ in modules) { }
                byte[] payload = new byte[64];
                Buffer.BlockCopy(BitConverter.GetBytes(Base), 0, payload, 0, 8);
                Buffer.BlockCopy(BitConverter.GetBytes(0x100UL), 0, payload, 8, 8);
                fixed (byte* bytes = payload)
                {
                    var record = new TraceEventNativeMethods.EVENT_RECORD();
                    record.EventHeader.Flags = TraceEventNativeMethods.EVENT_HEADER_FLAG_64_BIT_HEADER;
                    record.EventHeader.Version = 2;
                    record.EventHeader.Opcode = 10;
                    record.EventHeader.TimeStamp = 3;
                    record.UserData = (IntPtr)bytes;
                    record.UserDataLength = (ushort)payload.Length;
                    var image = new ImageLoadTraceData(null, 0, 0, "Image", Guid.Empty, 10, "Load",
                        Guid.Empty, "Kernel", null);
                    image.eventRecord = &record;
                    image.userData = record.UserData;
                    var native = modules.ImageLoadOrUnload(image, true, "shared.so");
                    Assert.NotSame(universal, native);
                    Assert.Equal(0x100, universal.ImageSize);
                    Assert.Equal(0x100, native.ImageSize);
                    Assert.Same(native, modules.GetLegacyModuleContainingAddress(Base, 3).ModuleFile);
                }
            }
        }

        [Fact]
        public void LiveModuleLookupHonorsPartialUnloadsAndOverlays()
        {
            using (var log = (TraceLog)Activator.CreateInstance(typeof(TraceLog), nonPublic: true))
            {
                typeof(TraceLog).GetProperty("IsRealTime").SetValue(log, true);
                const ulong baseAddress = 0x100000;
                var process = log.Processes.GetOrCreateProcess(10, 1);
                var modules = process.LoadedModules;
                modules.UniversalMapping("base", baseAddress, baseAddress + 0xff, 1, null, true, out var baseModule, out var baseManaged);
                var baseLifetime = modules.RecordUniversalMapping(baseAddress, baseAddress + 0xff, 1, baseModule, baseManaged);
                modules.UniversalMapping("overlay", baseAddress + 0x20, baseAddress + 0x7f, 2, null, true, out var overlay, out var overlayManaged);
                var overlayLifetime = modules.RecordUniversalMapping(baseAddress + 0x20, baseAddress + 0x7f, 2, overlay, overlayManaged);
                overlayLifetime.Unload(baseAddress + 0x40, baseAddress + 0x5f, 3);
                baseLifetime.Unload(baseAddress + 0x50, baseAddress + 0x5f, 3);

                var addresses = log.CodeAddresses;
                TraceModuleFile Resolve(ulong address)
                {
                    var index = addresses.GetOrCreateCodeAddressIndex(process, address);
                    addresses.MethodIndex(index);
                    return addresses.ModuleFile(index);
                }
                Assert.Equal("overlay", Resolve(baseAddress + 0x30).FilePath);
                Assert.Equal("base", Resolve(baseAddress + 0x40).FilePath);
                Assert.Null(Resolve(baseAddress + 0x50));
            }
        }

        [Fact]
        public void UniversalModuleExtentIncludesLastByte()
        {
            using (var log = (TraceLog)Activator.CreateInstance(typeof(TraceLog), nonPublic: true))
            {
                var modules = log.Processes.GetOrCreateProcess(10, 1).LoadedModules;
                modules.UniversalMapping("normal", 0x100000, 0x1000ff, 1, null, true, out var normal, out var normalManaged);
                modules.RecordUniversalMapping(0x100000, 0x1000ff, 1, normal, normalManaged);
                modules.UniversalMapping("single", 0x200000, 0x200000, 1, null, true, out var single, out var singleManaged);
                modules.RecordUniversalMapping(0x200000, 0x200000, 1, single, singleManaged);
                modules.UniversalMapping("large", 0x300000000, 0x400000010, 1, null, true, out var large, out var largeManaged);
                modules.RecordUniversalMapping(0x300000000, 0x400000010, 1, large, largeManaged);
                modules.UniversalMapping("top", ulong.MaxValue - 1, ulong.MaxValue, 1, null, true, out var top, out var topManaged);
                modules.RecordUniversalMapping(ulong.MaxValue - 1, ulong.MaxValue, 1, top, topManaged);
                Assert.Equal(0x100, normal.ModuleFile.ImageSize);
                Assert.Equal(0x100100UL, normal.ModuleFile.ImageEnd);
                Assert.Equal(1, single.ModuleFile.ImageSize);
                Assert.Equal(0x200001UL, single.ModuleFile.ImageEnd);
                Assert.Equal(0x100000011L, large.ModuleFile.ImageSize);
                Assert.Equal(0x400000011UL, large.ModuleFile.ImageEnd);
                Assert.Equal(2, top.ModuleFile.ImageSize);
                Assert.Equal(0UL, top.ModuleFile.ImageEnd);
            }
        }

        [Fact]
        public void LiveQueriesEndAtProcessExitWithoutAnotherEvent()
        {
            using (var stream = new MemoryStream(BuildLifecycleNettrace(true, distinctModules: true)))
            using (var source = new EventPipeEventSource(stream))
            using (var log = (TraceLog)Activator.CreateInstance(typeof(TraceLog), nonPublic: true))
            {
                log.rawEventSourceToConvert = source;
                source.HeadersDeserialized += () =>
                {
                    log._syncTimeQPC = source._syncTimeQPC;
                    log._syncTimeUTC = source._syncTimeUTC;
                    log._QPCFreq = source._QPCFreq;
                    log.sessionStartTimeQPC = source.sessionStartTimeQPC;
                };
                var converter = new NettraceUniversalConverter();
                converter.BeforeProcess(log, source);
                var parser = new UniversalSystemTraceEventParser(source);
                TraceProcess exited = null;
                parser.ProcessExit += data =>
                {
                    if (data.ProcessID == ReusePid)
                    {
                        exited = log.Processes.GetProcess(ReusePid, data.TimeStampQPC);
                        double atExit = log.QPCTimeToRelMSec(data.TimeStampQPC);
                        double afterExit = log.QPCTimeToRelMSec(data.TimeStampQPC + 1);
                        Assert.NotNull(exited.LoadedModules.GetModuleContainingAddress(Base, atExit));
                        Assert.Null(exited.LoadedModules.GetModuleContainingAddress(Base, afterExit));
                        Assert.NotNull(exited.LoadedModules.GetLoadedModule("[bpf]", atExit));
                        Assert.Null(exited.LoadedModules.GetLoadedModule("[bpf]", afterExit));
                    }
                };
                source.Process();
                Assert.NotNull(exited);
            }
        }

        [Fact]
        public void LiveFrameRetainsModuleFromBeforeOverlay()
        {
            using (var stream = new MemoryStream(BuildLifecycleNettrace(true, distinctModules: true)))
            using (var source = new EventPipeEventSource(stream))
            using (var log = (TraceLog)Activator.CreateInstance(typeof(TraceLog), nonPublic: true))
            {
                typeof(TraceLog).GetProperty("IsRealTime").SetValue(log, true);
                log.rawEventSourceToConvert = source;
                var converter = new NettraceUniversalConverter();
                var parser = new UniversalEventsTraceEventParser(source);
                CodeAddressIndex oldIndex = CodeAddressIndex.Invalid;
                CodeAddressIndex overlayIndex = CodeAddressIndex.Invalid;
                parser.cpu += data =>
                {
                    if (data.ProcessID == ReusePid && (data.TimeStampQPC == 299 || data.TimeStampQPC == 300))
                    {
                        var process = log.Processes.GetOrCreateProcess(data.ProcessID, data.TimeStampQPC);
                        var index = log.CodeAddresses.GetOrCreateCodeAddressIndex(process, Base + 0x40);
                        if (data.TimeStampQPC == 299) { oldIndex = index; }
                        else { overlayIndex = index; }
                    }
                };
                converter.BeforeProcess(log, source);
                source.Process();
                Assert.NotEqual(CodeAddressIndex.Invalid, oldIndex);
                Assert.NotEqual(CodeAddressIndex.Invalid, overlayIndex);
                Assert.Equal("old.so", log.CodeAddresses.ModuleFile(oldIndex).FilePath);
                Assert.Equal("new.so", log.CodeAddresses.ModuleFile(overlayIndex).FilePath);
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public unsafe void LiveGapFrameDoesNotAcquireLaterUniversalModule(bool hasNativeImage)
        {
            using (var stream = new MemoryStream(BuildLifecycleNettrace(true, includeNativeBeforeMapping: true, distinctModules: true)))
            using (var source = new EventPipeEventSource(stream))
            using (var log = (TraceLog)Activator.CreateInstance(typeof(TraceLog), nonPublic: true))
            {
                typeof(TraceLog).GetProperty("IsRealTime").SetValue(log, true);
                log.rawEventSourceToConvert = source;
                log._QPCFreq = 1000;
                log._syncTimeQPC = 1;
                log._syncTimeUTC = new DateTime(2020, 1, 1);
                log.sessionStartTimeQPC = 1;
                var converter = new NettraceUniversalConverter();
                var systems = new UniversalSystemTraceEventParser(source);
                systems.ProcessCreate += data =>
                {
                    if (hasNativeImage && data.ProcessID == ReusePid && data.TimeStampQPC == 100)
                    {
                        var process = log.Processes.GetOrCreateProcess(data.ProcessID, data.TimeStampQPC);
                        LoadTestImage(process.LoadedModules, TraceEventOpcode.Start, data.TimeStampQPC, Base, 0x100, "native.so");
                    }
                };
                var parser = new UniversalEventsTraceEventParser(source);
                CodeAddressIndex gap = CodeAddressIndex.Invalid;
                bool checkedGap = false;
                parser.cpu += data =>
                {
                    if (data.ProcessID == ReusePid && data.TimeStampQPC == 150)
                    {
                        var process = log.Processes.GetOrCreateProcess(data.ProcessID, data.TimeStampQPC);
                        gap = log.CodeAddresses.GetOrCreateCodeAddressIndex(process, Base + 0x40);
                    }
                    else if (data.ProcessID == ReusePid && data.TimeStampQPC == 300 && !checkedGap)
                    {
                        Assert.NotEqual(CodeAddressIndex.Invalid, gap);
                        var file = log.CodeAddresses.ModuleFile(gap);
                        if (hasNativeImage) { Assert.Equal("native.so", file.FilePath); }
                        else { Assert.Null(file); }
                        checkedGap = true;
                    }
                };
                converter.BeforeProcess(log, source);
                source.Process();
                Assert.True(checkedGap);
            }
        }

        [Fact]
        public unsafe void LiveGapFrameDoesNotAcquireLaterNativeImage()
        {
            using (var stream = new MemoryStream(BuildLifecycleNettrace(true, includeNativeBeforeMapping: true, distinctModules: true)))
            using (var source = new EventPipeEventSource(stream))
            using (var log = (TraceLog)Activator.CreateInstance(typeof(TraceLog), nonPublic: true))
            {
                typeof(TraceLog).GetProperty("IsRealTime").SetValue(log, true);
                log.rawEventSourceToConvert = source;
                log._QPCFreq = 1000;
                log._syncTimeQPC = 1;
                log._syncTimeUTC = new DateTime(2020, 1, 1);
                log.sessionStartTimeQPC = 1;
                var converter = new NettraceUniversalConverter();
                var parser = new UniversalEventsTraceEventParser(source);
                CodeAddressIndex gap = CodeAddressIndex.Invalid;
                bool checkedGap = false;
                parser.cpu += data =>
                {
                    if (data.ProcessID != ReusePid) { return; }
                    var process = log.Processes.GetOrCreateProcess(data.ProcessID, data.TimeStampQPC);
                    if (data.TimeStampQPC == 150)
                    {
                        gap = log.CodeAddresses.GetOrCreateCodeAddressIndex(process, Base + 0x40);
                    }
                    else if (data.TimeStampQPC == 300 && !checkedGap)
                    {
                        LoadTestImage(process.LoadedModules, TraceEventOpcode.Start, data.TimeStampQPC, Base, 0x100, "native.so");
                        Assert.NotEqual(CodeAddressIndex.Invalid, gap);
                        Assert.Null(log.CodeAddresses.ModuleFile(gap));
                        checkedGap = true;
                    }
                };
                converter.BeforeProcess(log, source);
                source.Process();
                Assert.True(checkedGap);
            }
        }

        [Fact]
        public void LiveFrameFirstReadAtProcessExitRetainsModule()
        {
            using (var stream = new MemoryStream(BuildLifecycleNettrace(true, distinctModules: true, includeSampleBeforeExit: true)))
            using (var source = new EventPipeEventSource(stream))
            using (var log = (TraceLog)Activator.CreateInstance(typeof(TraceLog), nonPublic: true))
            {
                typeof(TraceLog).GetProperty("IsRealTime").SetValue(log, true);
                log.rawEventSourceToConvert = source;
                var converter = new NettraceUniversalConverter();
                var samples = new UniversalEventsTraceEventParser(source);
                CodeAddressIndex finalIndex = CodeAddressIndex.Invalid;
                samples.cpu += data =>
                {
                    if (data.ProcessID == ReusePid && data.TimeStampQPC == 799)
                    {
                        var process = log.Processes.GetOrCreateProcess(data.ProcessID, data.TimeStampQPC);
                        finalIndex = log.CodeAddresses.GetOrCreateCodeAddressIndex(process, Base + 0x40);
                    }
                };
                converter.BeforeProcess(log, source);
                bool observed = false;
                var systems = new UniversalSystemTraceEventParser(source);
                systems.ProcessExit += data =>
                {
                    if (data.ProcessID == ReusePid)
                    {
                        Assert.NotEqual(CodeAddressIndex.Invalid, finalIndex);
                        Assert.Equal("[bpf]", log.CodeAddresses[finalIndex].ModuleFile.FilePath);
                        observed = true;
                    }
                };
                source.Process();
                Assert.True(observed);
            }
        }

        [Fact]
        public void FinalCaptureUsesNewestLiveMappingAtInclusiveBoundaries()
        {
            var samples = GetLeafFrames(BuildLifecycleNettrace(true, includeFinalOverlays: true));
            AssertSample(samples, OtherPid, 960, Base, "other-process");
            AssertSample(samples, OtherPid, 960, Base + 0x40, "early-overlay");
            AssertSample(samples, OtherPid, 960, Base + 0x50, "early-overlay");
            AssertSample(samples, OtherPid, 960, Base + 0x5f, "late-overlay");
            AssertSample(samples, OtherPid, 960, Base + 0x80, "late-overlay");
        }

        [Fact]
        public void ModuleQueriesUseEventTimesAtNonIntegralTickBoundaries()
        {
            using (var stream = new MemoryStream(BuildLifecycleNettrace(true, distinctModules: true, highFrequency: true)))
            using (var source = new EventPipeEventSource(stream))
            using (var etlx = new MemoryStream())
            {
                TraceLog.CreateFromEventPipeEventSources(source,
                    new IOStreamStreamWriter(etlx, SerializationSettings.Default, leaveOpen: true), null);
                etlx.Position = 0;
                using (var log = new TraceLog(etlx))
                {
                    var process = log.Processes.GetProcess(ReusePid, 4259841L);
                    var modules = process.LoadedModules;
                    double transition = double.NaN;
                    foreach (TraceEvent data in log.Events)
                    {
                        if (data.ProcessID == ReusePid && data.TimeStampQPC == 4259841L)
                        {
                            transition = data.TimeStampRelativeMSec;
                            break;
                        }
                    }
                    Assert.False(double.IsNaN(transition));
                    double before = log.QPCTimeToRelMSec(4259840L);
                    double unload = log.QPCTimeToRelMSec(400L * 14199 + 141);
                    Assert.Equal("old.so", modules.GetModuleContainingAddress(Base + 0x40, before).FilePath);
                    Assert.Equal("new.so", modules.GetModuleContainingAddress(Base + 0x40, transition).FilePath);
                    Assert.NotNull(modules.GetLoadedModule("new.so", transition));
                    Assert.Null(modules.GetLoadedModule("new.so", before));
                    Assert.Equal("old.so", modules.GetModuleContainingAddress(Base + 0x50, unload).FilePath);
                }
            }
        }

        /// <summary>
        /// Readers that ignore stable event ID 6 keep mappings and can incorrectly retain unloaded symbols.
        /// </summary>
        [Fact]
        public void IgnoringUnloadEventsRetainsStaleSymbols()
        {
            var samples = GetLeafFrames(BuildLifecycleNettrace(true, includeUnloads: false));
            AssertSample(samples, ReusePid, 500, Base + 0x40, "B");
            AssertSample(samples, ReusePid, 700, Base + 0x40, "replacement");
        }

        /// <summary>
        /// The stable unload template exposes its three varints and process header to raw readers.
        /// </summary>
        [Fact]
        public void MappingUnloadPayloadIsAvailableToRawReaders()
        {
            using (var stream = new MemoryStream(BuildLifecycleNettrace(true)))
            using (var source = new EventPipeEventSource(stream))
            {
                var parser = new UniversalSystemTraceEventParser(source);
                var unloads = new List<(int pid, ulong id, ulong start, ulong end)>();
                parser.ProcessMappingUnload += data =>
                {
                    Assert.Equal(6, (int)data.ID);
                    Assert.Equal(new[] { "Id", "StartAddress", "EndAddress" }, data.PayloadNames);
                    Assert.Equal(data.Id, data.PayloadValue(0));
                    Assert.Equal(data.StartAddress, data.PayloadValue(1));
                    Assert.Equal(data.EndAddress, data.PayloadValue(2));
                    unloads.Add((data.ProcessID, data.Id, data.StartAddress, data.EndAddress));
                };
                source.Process();
                Assert.Equal(8, unloads.Count);
                Assert.Contains((ReusePid, 2UL, Base + 0x50, Base + 0x5f), unloads);
                Assert.Contains((30, 1UL, ulong.MaxValue, ulong.MaxValue), unloads);
            }
        }

        [Fact]
        public void MappingUnloadHandlerCanBeRemoved()
        {
            using (var stream = new MemoryStream(BuildLifecycleNettrace(true)))
            using (var source = new EventPipeEventSource(stream))
            {
                var parser = new UniversalSystemTraceEventParser(source);
                int count = 0;
                Action<Microsoft.Diagnostics.Tracing.Parsers.Universal.Events.ProcessMappingUnloadTraceData> handler = _ => count++;
                parser.ProcessMappingUnload += handler;
                parser.ProcessMappingUnload -= handler;
                source.Process();
                Assert.Equal(0, count);
            }
        }

        [Fact]
        public void DelayedSymbolUsesItsMappingModule()
        {
            var samples = GetLeafFrames(BuildLifecycleNettrace(true, distinctModules: true));
            AssertSample(samples, ReusePid, 299, Base + 0x40, "A", "old.so");
            AssertSample(samples, ReusePid, 300, Base + 0x40, "B", "new.so");
        }

        [Fact]
        public void ProcessExitPreservesDeferredClrSymbolsOutsideUniversalMappings()
        {
            byte[] trace = BuildLifecycleNettrace(true, includeClrMethod: true);
            int methodEvents = 0;
            using (var stream = new MemoryStream(trace))
            using (var source = new EventPipeEventSource(stream))
            {
                source.Clr.MethodLoadVerbose += _ => methodEvents++;
                source.Process();
            }
            Assert.Equal(1, methodEvents);
            var samples = GetLeafFrames(trace);
            var sample = samples.Find(s => s.pid == ReusePid && s.time == 799 && s.address == 0x12345000);
            Assert.Equal(ReusePid, sample.pid);
            Assert.NotNull(sample.method);
            Assert.Contains("ClrMethod", sample.method);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void EventAddressFieldsFollowMappingChangesAtSameTimestamp(bool mappingFirst)
        {
            using (var stream = new MemoryStream(BuildLifecycleNettrace(mappingFirst, distinctModules: true, includeAddressEvents: true)))
            using (var source = new EventPipeEventSource(stream))
            using (var etlx = new MemoryStream())
            {
                ((ITraceParserServices)source).RegisterEventTemplate(new AddressFieldTraceData());
                TraceLog.CreateFromEventPipeEventSources(source,
                    new IOStreamStreamWriter(etlx, SerializationSettings.Default, leaveOpen: true), null);
                etlx.Position = 0;
                using (var log = new TraceLog(etlx))
                {
                    var methods = new Dictionary<long, string>();
                    foreach (TraceEvent data in log.Events)
                    {
                        if (data.ProviderGuid == AddressEventProviderGuid)
                        {
                            var index = log.GetCodeAddressIndexAtEvent(Base + 0x40, data);
                            Assert.NotEqual(CodeAddressIndex.Invalid, index);
                            methods[data.TimeStampQPC] = log.CodeAddresses[index].Method?.FullMethodName;
                        }
                    }
                    Assert.Equal("A", methods[299]);
                    Assert.Equal("B", methods[300]);
                    Assert.Equal("A", methods[200]);
                    Assert.Null(methods[500]);
                }
            }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void SeparateStackWalkFollowsMappingAtSameTimestamp(bool mappingFirst)
        {
            var samples = GetLeafFrames(BuildLifecycleNettrace(mappingFirst, includeSeparateStack: true));
            AssertSample(samples, ReusePid, 300, Base + 0x41, "B");
        }

        [Fact]
        public void SameTimeMappingChangeRebindsBlockingStack()
        {
            const EventIndex eventIndex = (EventIndex)10000;
            const EventIndex blockingEventIndex = (EventIndex)10001;
            using (var stream = new MemoryStream(BuildLifecycleNettrace(false)))
            using (var source = new EventPipeEventSource(stream))
            using (var etlx = new MemoryStream())
            using (var log = (TraceLog)Activator.CreateInstance(typeof(TraceLog), nonPublic: true))
            {
                log.rawEventSourceToConvert = source;
                log.options = new TraceLogOptions();
                var parser = new UniversalEventsTraceEventParser(source);
                bool added = false;
                parser.cpu += data =>
                {
                    if (!added && data.ProcessID == ReusePid && data.TimeStampQPC == 300)
                    {
                        var process = log.Processes.GetOrCreateProcess(data.ProcessID, data.TimeStampQPC);
                        var thread = log.Threads.GetOrCreateThread(data.ThreadID, data.TimeStampQPC, process);
                        var address = log.CodeAddresses.GetOrCreateCodeAddressIndex(process, Base + 0x41);
                        var stack = log.CallStacks.InternCallStackIndex(address, TraceCallStacks.GetRootForThread(thread.ThreadIndex));
                        var incomplete = new TraceLog.IncompleteStack();
                        incomplete.Initialize(eventIndex, thread, blockingEventIndex, data.TimeStampQPC);
                        incomplete.LogUserStackFragment(stack, log);
                        added = true;
                    }
                };
                using (var writer = new IOStreamStreamWriter(etlx, SerializationSettings.Default, leaveOpen: true))
                using (var serializer = new Serializer(writer, log)) { }

                Assert.True(added);
                var stackIndex = log.GetCallStackIndexForEventIndex(eventIndex);
                Assert.Equal(stackIndex, log.GetCallStackIndexForCSwitchBlockingEventIndex(blockingEventIndex));
                Assert.Equal("B", log.CodeAddresses[log.CallStacks.CodeAddressIndex(stackIndex)].Method.FullMethodName);
            }
        }

        [Fact]
        public void UnrelatedNativeModuleResolvesAfterUniversalProcessing()
        {
            using (var stream = new MemoryStream(BuildLifecycleNettrace(true, includeNativeSample: true)))
            using (var source = new EventPipeEventSource(stream))
            using (var etlx = new MemoryStream())
            using (var log = (TraceLog)Activator.CreateInstance(typeof(TraceLog), nonPublic: true))
            {
                log.rawEventSourceToConvert = source;
                log.options = new TraceLogOptions();
                var parser = new UniversalEventsTraceEventParser(source);
                bool added = false;
                parser.cpu += data =>
                {
                    if (!added && data.ProcessID == OtherPid && data.TimeStampQPC == 950)
                    {
                        var process = log.Processes.GetOrCreateProcess(data.ProcessID, data.TimeStampQPC);
                        process.LoadedModules.UniversalMapping("native.so", 0x12345000, 0x12345fff, data.TimeStampQPC, null);
                        added = true;
                    }
                };
                using (var writer = new IOStreamStreamWriter(etlx, SerializationSettings.Default, leaveOpen: true))
                using (var serializer = new Serializer(writer, log)) { }
                Assert.True(added);
                etlx.Position = 0;
                using (var converted = new TraceLog(etlx))
                {
                    foreach (TraceEvent data in converted.Events)
                    {
                        if (data.ProcessID == OtherPid && data.TimeStampQPC == 950 &&
                            data.CallStack()?.CodeAddress.Address == 0x12345000)
                        {
                            Assert.Equal("native.so", data.CallStack().CodeAddress.ModuleName);
                            return;
                        }
                    }
                }
                Assert.Fail("Native sample not found.");
            }
        }

        [Fact]
        public void NativeModuleCanReuseUnloadedUniversalRange()
        {
            using (var stream = new MemoryStream(BuildLifecycleNettrace(true, includeNativeReusedSample: true)))
            using (var source = new EventPipeEventSource(stream))
            using (var etlx = new MemoryStream())
            using (var log = (TraceLog)Activator.CreateInstance(typeof(TraceLog), nonPublic: true))
            {
                log.rawEventSourceToConvert = source;
                log.options = new TraceLogOptions();
                var parser = new UniversalSystemTraceEventParser(source);
                parser.ProcessMappingUnload += data =>
                {
                    if (data.ProcessID == OtherPid && data.Id == 1)
                    {
                        var process = log.Processes.GetOrCreateProcess(data.ProcessID, data.TimeStampQPC);
                        process.LoadedModules.UniversalMapping("native.so", Base, Base + 0xff, data.TimeStampQPC, null);
                    }
                };
                using (var writer = new IOStreamStreamWriter(etlx, SerializationSettings.Default, leaveOpen: true))
                using (var serializer = new Serializer(writer, log)) { }
                etlx.Position = 0;
                using (var converted = new TraceLog(etlx))
                {
                    foreach (TraceEvent data in converted.Events)
                    {
                        if (data.ProcessID == OtherPid && data.TimeStampQPC == 960 &&
                            data.CallStack()?.CodeAddress.Address == Base + 0x40)
                        {
                            Assert.Equal("native.so", data.CallStack().CodeAddress.ModuleName);
                            return;
                        }
                    }
                }
                Assert.Fail("Native sample not found.");
            }
        }

        [Fact]
        public void NativeModuleBeforeUniversalMappingRetainsEarlierSample()
        {
            using (var stream = new MemoryStream(BuildLifecycleNettrace(true, includeNativeBeforeMapping: true)))
            using (var source = new EventPipeEventSource(stream))
            using (var etlx = new MemoryStream())
            using (var log = (TraceLog)Activator.CreateInstance(typeof(TraceLog), nonPublic: true))
            {
                log.rawEventSourceToConvert = source;
                log.options = new TraceLogOptions();
                var systems = new UniversalSystemTraceEventParser(source);
                systems.ProcessCreate += data =>
                {
                    if (data.ProcessID == ReusePid)
                    {
                        var process = log.Processes.GetOrCreateProcess(data.ProcessID, data.TimeStampQPC);
                        process.LoadedModules.UniversalMapping("native.so", Base, Base + 0xff, data.TimeStampQPC, null);
                    }
                };
                using (var writer = new IOStreamStreamWriter(etlx, SerializationSettings.Default, leaveOpen: true))
                using (var serializer = new Serializer(writer, log)) { }
                etlx.Position = 0;
                using (var converted = new TraceLog(etlx))
                {
                    bool found = false;
                    foreach (TraceEvent data in converted.Events)
                    {
                        if (data.ProcessID == ReusePid && data.TimeStampQPC == 150 && data.CallStack() != null)
                        {
                            Assert.Equal("native.so", data.CallStack().CodeAddress.ModuleName);
                            found = true;
                        }
                    }
                    Assert.True(found);
                }
            }
        }

        [Fact]
        public unsafe void NativeRundownPreservesSamplesBeforeItsRecord()
        {
            using (var stream = new MemoryStream(BuildLifecycleNettrace(true, distinctModules: true,
                includeRundownSample: true, includeNativeBeforeMapping: true)))
            using (var source = new EventPipeEventSource(stream))
            using (var etlx = new MemoryStream())
            using (var log = (TraceLog)Activator.CreateInstance(typeof(TraceLog), nonPublic: true))
            {
                log.rawEventSourceToConvert = source;
                log.options = new TraceLogOptions();
                var parser = new UniversalEventsTraceEventParser(source);
                bool added = false;
                parser.cpu += data =>
                {
                    if (!added && data.ProcessID == ReusePid && data.TimeStampQPC == 300)
                    {
                        var process = log.Processes.GetOrCreateProcess(data.ProcessID, data.TimeStampQPC);
                        LoadTestImage(process.LoadedModules, TraceEventOpcode.DataCollectionStart, data.TimeStampQPC, Base, 0x200, "native.so");
                        added = true;
                    }
                };
                using (var writer = new IOStreamStreamWriter(etlx, SerializationSettings.Default, leaveOpen: true))
                using (var serializer = new Serializer(writer, log)) { }
                Assert.True(added);
                etlx.Position = 0;
                using (var converted = new TraceLog(etlx))
                {
                    var found = new HashSet<long>();
                    foreach (TraceEvent data in converted.Events)
                    {
                        if (data.ProcessID == ReusePid && data.CallStack() != null &&
                            ((data.TimeStampQPC == 150 && data.CallStack().CodeAddress.Address == Base + 0x40) ||
                             (data.TimeStampQPC == 299 && data.CallStack().CodeAddress.Address == Base + 0x100)))
                        {
                            Assert.Equal("native.so", data.CallStack().CodeAddress.ModuleName);
                            found.Add(data.TimeStampQPC);
                        }
                    }
                    Assert.Equal(2, found.Count);
                    var module = converted.Processes.GetProcess(ReusePid, 299).LoadedModules.GetModuleContainingAddress(Base, 199);
                    Assert.Equal(0x100, module.ModuleFile.ImageSize);
                    Assert.Equal(Base + 0x100, module.ModuleFile.ImageEnd);
                }
            }
        }

        [Fact]
        public unsafe void LaterRundownDoesNotBackdateAcrossPriorNativeUnload()
        {
            using (var stream = new MemoryStream(BuildLifecycleNettrace(true, distinctModules: true, includeNativeBeforeMapping: true)))
            using (var source = new EventPipeEventSource(stream))
            using (var etlx = new MemoryStream())
            using (var log = (TraceLog)Activator.CreateInstance(typeof(TraceLog), nonPublic: true))
            {
                log.rawEventSourceToConvert = source;
                log.options = new TraceLogOptions();
                var systems = new UniversalSystemTraceEventParser(source);
                systems.ProcessCreate += data =>
                {
                    if (data.ProcessID == ReusePid && data.TimeStampQPC == 100)
                    {
                        var modules = log.Processes.GetOrCreateProcess(data.ProcessID, data.TimeStampQPC).LoadedModules;
                        LoadTestImage(modules, TraceEventOpcode.Start, data.TimeStampQPC, Base, 0x200, "old-native.so");
                    }
                };
                var samples = new UniversalEventsTraceEventParser(source);
                bool unloaded = false, rundown = false;
                samples.cpu += data =>
                {
                    if (data.ProcessID != ReusePid) { return; }
                    var modules = log.Processes.GetOrCreateProcess(data.ProcessID, data.TimeStampQPC).LoadedModules;
                    if (!unloaded && data.TimeStampQPC == 150)
                    {
                        LoadTestImage(modules, TraceEventOpcode.Stop, data.TimeStampQPC, Base, 0x200, "old-native.so", false);
                        unloaded = true;
                    }
                    else if (!rundown && data.TimeStampQPC == 300)
                    {
                        LoadTestImage(modules, TraceEventOpcode.DataCollectionStart, data.TimeStampQPC, Base, 0x200, "later-native.so");
                        rundown = true;
                    }
                };
                using (var writer = new IOStreamStreamWriter(etlx, SerializationSettings.Default, leaveOpen: true))
                using (var serializer = new Serializer(writer, log)) { }
                Assert.True(unloaded && rundown);
                etlx.Position = 0;
                using (var converted = new TraceLog(etlx))
                {
                    bool found = false;
                    foreach (TraceEvent data in converted.Events)
                    {
                        if (data.ProcessID == ReusePid && data.TimeStampQPC == 150 &&
                            data.CallStack()?.CodeAddress.Address == Base + 0x40)
                        {
                            Assert.Equal("", data.CallStack().CodeAddress.ModuleName);
                            found = true;
                        }
                    }
                    Assert.True(found);
                }
            }
        }

        [Fact]
        public unsafe void LaterRundownDoesNotBackdateAnActualNativeLoad()
        {
            using (var stream = new MemoryStream(BuildLifecycleNettrace(true, distinctModules: true, includeNativeBeforeMapping: true)))
            using (var source = new EventPipeEventSource(stream))
            using (var etlx = new MemoryStream())
            using (var log = (TraceLog)Activator.CreateInstance(typeof(TraceLog), nonPublic: true))
            {
                log.rawEventSourceToConvert = source;
                log.options = new TraceLogOptions();
                var parser = new UniversalEventsTraceEventParser(source);
                bool loaded = false, rundown = false;
                parser.cpu += data =>
                {
                    if (data.ProcessID != ReusePid) { return; }
                    var modules = log.Processes.GetOrCreateProcess(data.ProcessID, data.TimeStampQPC).LoadedModules;
                    if (!loaded && data.TimeStampQPC == 300)
                    {
                        LoadTestImage(modules, TraceEventOpcode.Start, data.TimeStampQPC, Base, 0x200, "native.so");
                        loaded = true;
                    }
                    else if (!rundown && data.TimeStampQPC == 399)
                    {
                        LoadTestImage(modules, TraceEventOpcode.DataCollectionStart, data.TimeStampQPC, Base, 0x200, "native.so");
                        rundown = true;
                    }
                };
                using (var writer = new IOStreamStreamWriter(etlx, SerializationSettings.Default, leaveOpen: true))
                using (var serializer = new Serializer(writer, log)) { }
                Assert.True(loaded && rundown);
                etlx.Position = 0;
                using (var converted = new TraceLog(etlx))
                {
                    bool found = false;
                    foreach (TraceEvent data in converted.Events)
                    {
                        if (data.ProcessID == ReusePid && data.TimeStampQPC == 150 &&
                            data.CallStack()?.CodeAddress.Address == Base + 0x40)
                        {
                            Assert.Equal("", data.CallStack().CodeAddress.ModuleName);
                            found = true;
                        }
                    }
                    Assert.True(found);
                }
            }
        }

        [Fact]
        public unsafe void NativeUnloadDoesNotClaimLiveUniversalOverlay()
        {
            using (var stream = new MemoryStream(BuildLifecycleNettrace(true, distinctModules: true, includeRundownSample: true)))
            using (var source = new EventPipeEventSource(stream))
            using (var etlx = new MemoryStream())
            using (var log = (TraceLog)Activator.CreateInstance(typeof(TraceLog), nonPublic: true))
            {
                log.rawEventSourceToConvert = source;
                log.options = new TraceLogOptions();
                var systems = new UniversalSystemTraceEventParser(source);
                systems.ProcessCreate += data =>
                {
                    if (data.ProcessID == ReusePid && data.TimeStampQPC == 100)
                    {
                        var process = log.Processes.GetOrCreateProcess(data.ProcessID, data.TimeStampQPC);
                        LoadTestImage(process.LoadedModules, TraceEventOpcode.Start, data.TimeStampQPC, Base, 0x200, "native.so");
                    }
                };
                var samples = new UniversalEventsTraceEventParser(source);
                bool unloaded = false;
                samples.cpu += data =>
                {
                    if (!unloaded && data.ProcessID == ReusePid && data.TimeStampQPC == 399)
                    {
                        var process = log.Processes.GetOrCreateProcess(data.ProcessID, data.TimeStampQPC);
                        LoadTestImage(process.LoadedModules, TraceEventOpcode.Stop, data.TimeStampQPC, Base, 0x200, "native.so", false);
                        unloaded = true;
                    }
                };
                using (var writer = new IOStreamStreamWriter(etlx, SerializationSettings.Default, leaveOpen: true))
                using (var serializer = new Serializer(writer, log)) { }
                Assert.True(unloaded);
                etlx.Position = 0;
                using (var converted = new TraceLog(etlx))
                {
                    var found = new Dictionary<ulong, string>();
                    foreach (TraceEvent data in converted.Events)
                    {
                        if (data.ProcessID == ReusePid && data.CallStack() != null &&
                            (data.TimeStampQPC == 299 || data.TimeStampQPC == 300))
                        {
                            var frame = data.CallStack().CodeAddress;
                            if (frame.Address == Base + 0x100 || frame.Address == Base + 0x40)
                            {
                                found[frame.Address] = frame.ModuleName;
                            }
                        }
                    }
                    Assert.Equal("native.so", found[Base + 0x100]);
                    Assert.Equal("new.so", found[Base + 0x40]);
                }
            }
        }

        [Fact]
        public unsafe void ClrNativeImageLookupPrefersLegacyModule()
        {
            using (var log = (TraceLog)Activator.CreateInstance(typeof(TraceLog), nonPublic: true))
            {
                log._QPCFreq = 1000;
                log._syncTimeQPC = 1;
                log._syncTimeUTC = new DateTime(2020, 1, 1);
                log.sessionStartTimeQPC = 1;
                var modules = log.Processes.GetOrCreateProcess(10, 1).LoadedModules;
                var native = LoadTestImage(modules, TraceEventOpcode.Start, 2, 0x100000, 0x100, "shared.so");
                modules.UniversalMapping("shared.so", 0x200000, 0x2000ff, 3, null, true,
                    out var universal, out var universalManaged);
                modules.RecordUniversalMapping(0x200000, 0x2000ff, 3, universal, universalManaged);
                Assert.Same(native, modules.GetLoadedModule("shared.so", 4L).ModuleFile);
                Assert.Same(native, modules.GetLoadedModule("shared.so", 4L, TraceLoadedModuleKind.Native).ModuleFile);
                Assert.Same(universalManaged, modules.GetLoadedModule("shared.so", 4L, TraceLoadedModuleKind.Managed));
                LoadTestImage(modules, TraceEventOpcode.Stop, 5, 0x100000, 0x100, "shared.so", false);
                Assert.Same(universal, modules.GetLoadedModule("shared.so", 6L));
            }
        }

        private static unsafe TraceModuleFile LoadTestImage(TraceLoadedModules modules, TraceEventOpcode opcode,
            long time, ulong address, ulong size, string name, bool isLoad = true)
        {
            byte[] payload = new byte[64];
            Buffer.BlockCopy(BitConverter.GetBytes(address), 0, payload, 0, 8);
            Buffer.BlockCopy(BitConverter.GetBytes(size), 0, payload, 8, 8);
            fixed (byte* bytes = payload)
            {
                var record = new TraceEventNativeMethods.EVENT_RECORD();
                record.EventHeader.Flags = TraceEventNativeMethods.EVENT_HEADER_FLAG_64_BIT_HEADER;
                record.EventHeader.Version = 2;
                record.EventHeader.Opcode = (byte)opcode;
                record.EventHeader.TimeStamp = time;
                record.UserData = (IntPtr)bytes;
                record.UserDataLength = (ushort)payload.Length;
                var image = new ImageLoadTraceData(null, 0, 0, "Image", Guid.Empty, (int)opcode, "Load",
                    Guid.Empty, "Kernel", null);
                image.eventRecord = &record;
                image.userData = record.UserData;
                return modules.ImageLoadOrUnload(image, isLoad, name);
            }
        }

        [Fact]
        public void NativeLoadDoesNotBackdateIntoUnknownGap()
        {
            using (var stream = new MemoryStream(BuildLifecycleNettrace(true, includeNativeReusedSample: true)))
            using (var source = new EventPipeEventSource(stream))
            using (var etlx = new MemoryStream())
            using (var log = (TraceLog)Activator.CreateInstance(typeof(TraceLog), nonPublic: true))
            {
                log.rawEventSourceToConvert = source;
                log.options = new TraceLogOptions();
                var parser = new UniversalEventsTraceEventParser(source);
                parser.cpu += data =>
                {
                    if (data.ProcessID == OtherPid && data.TimeStampQPC == 970)
                    {
                        var process = log.Processes.GetOrCreateProcess(data.ProcessID, data.TimeStampQPC);
                        log.universalConverter.OnNativeModuleLoad(log, process, Base, Base + 0xff, data.TimeStampQPC);
                        process.LoadedModules.UniversalMapping("native.so", Base, Base + 0xff, data.TimeStampQPC, null);
                    }
                };
                using (var writer = new IOStreamStreamWriter(etlx, SerializationSettings.Default, leaveOpen: true))
                using (var serializer = new Serializer(writer, log)) { }
                etlx.Position = 0;
                using (var converted = new TraceLog(etlx))
                {
                    var found = new Dictionary<long, string>();
                    foreach (TraceEvent data in converted.Events)
                    {
                        if (data.ProcessID == OtherPid && (data.TimeStampQPC == 960 || data.TimeStampQPC == 970) &&
                            data.CallStack()?.CodeAddress.Address == Base + 0x40)
                        {
                            found[data.TimeStampQPC] = data.CallStack().CodeAddress.ModuleName;
                        }
                    }
                    Assert.Equal(2, found.Count);
                    Assert.Equal("", found[960]);
                    Assert.Equal("native.so", found[970]);
                }
            }
        }

        [Fact]
        public void TracksRecentStacksForNonEventPipeSources()
        {
            using (var stream = new MemoryStream(BuildLifecycleNettrace(true)))
            using (var etlx = new MemoryStream())
            {
                TraceLog.CreateFromEventPipeEventSources(new EventPipeEventSource(stream),
                    new IOStreamStreamWriter(etlx, SerializationSettings.Default, leaveOpen: true), null);
                etlx.Position = 0;
                using (var log = new TraceLog(etlx))
                using (var source = log.Events.GetSource())
                {
                    var converter = new NettraceUniversalConverter();
                    converter.BeforeProcess(log, source);
                    var process = log.Processes.GetProcess(ReusePid, 299);
                    converter.OnStackAddedToEvent(process, (EventIndex)1, 300, (CallStackIndex)1);
                    var states = (System.Collections.IDictionary)converter.GetType()
                        .GetField("_mappingStates", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                        .GetValue(converter);
                    Assert.True(states.Contains(process));
                    var stacks = (System.Collections.ICollection)states[process].GetType().GetField("RecentStacks").GetValue(states[process]);
                    Assert.Single(stacks);
                }
            }
        }

        [Fact]
        public void SameTimeKernelAndUserMappingsRebindSharedStack()
        {
            const EventIndex eventIndex = (EventIndex)10000;
            const EventIndex blockingEventIndex = (EventIndex)10001;
            using (var stream = new MemoryStream(BuildLifecycleNettrace(true, includeKernelSameTime: true)))
            using (var source = new EventPipeEventSource(stream))
            using (var log = (TraceLog)Activator.CreateInstance(typeof(TraceLog), nonPublic: true))
            {
                log.pointerSize = 8;
                var converter = new NettraceUniversalConverter();
                var parser = new UniversalEventsTraceEventParser(source);
                CodeAddressIndex oldKernel = CodeAddressIndex.Invalid;
                CodeAddressIndex oldUser = CodeAddressIndex.Invalid;
                parser.cpu += data =>
                {
                    if (oldKernel == CodeAddressIndex.Invalid && data.ProcessID == ReusePid && data.TimeStampQPC == 300)
                    {
                        var process = log.Processes.GetOrCreateProcess(ReusePid, data.TimeStampQPC);
                        var thread = log.Threads.GetOrCreateThread(data.ThreadID, data.TimeStampQPC, process);
                        oldKernel = log.CodeAddresses.GetOrCreateCodeAddressIndex(process, Base + 0x40);
                        oldUser = log.CodeAddresses.GetOrCreateCodeAddressIndex(process, 0x12345000);
                        var stack = log.CallStacks.InternCallStackIndex(oldUser, TraceCallStacks.GetRootForThread(thread.ThreadIndex));
                        stack = log.CallStacks.InternCallStackIndex(oldKernel, stack);
                        var incomplete = new TraceLog.IncompleteStack();
                        incomplete.Initialize(eventIndex, thread, blockingEventIndex, data.TimeStampQPC);
                        incomplete.LogUserStackFragment(stack, log);
                        converter.OnStackAddedToEvent(process, eventIndex, data.TimeStampQPC, stack, blockingEventIndex);
                    }
                };
                converter.BeforeProcess(log, source);
                source.Process();
                Assert.NotEqual(CodeAddressIndex.Invalid, oldKernel);
                var updated = log.GetCallStackIndexForEventIndex(eventIndex);
                Assert.Equal(updated, log.GetCallStackIndexForCSwitchBlockingEventIndex(blockingEventIndex));
                var kernel = log.CallStacks.CodeAddressIndex(updated);
                var user = log.CallStacks.CodeAddressIndex(log.CallStacks.Caller(updated));
                Assert.NotEqual(oldKernel, kernel);
                Assert.NotEqual(oldUser, user);
                Assert.Equal(Base + 0x40, log.CodeAddresses.Address(kernel));
                Assert.Equal(0x12345000UL, log.CodeAddresses.Address(user));
                Assert.Equal(0, log.CodeAddresses.codeAddresses[(int)oldKernel].InclusiveCount);
                Assert.Equal(1, log.CodeAddresses.codeAddresses[(int)kernel].InclusiveCount);
                Assert.Equal(0, log.CodeAddresses.codeAddresses[(int)oldUser].InclusiveCount);
                Assert.Equal(1, log.CodeAddresses.codeAddresses[(int)user].InclusiveCount);
            }
        }

        [Fact]
        public unsafe void SameTimeMappingRebindsIncompleteKernelFragment()
        {
            const EventIndex eventIndex = (EventIndex)10000;
            using (var stream = new MemoryStream(BuildLifecycleNettrace(true, includeKernelSameTime: true)))
            using (var source = new EventPipeEventSource(stream))
            using (var log = (TraceLog)Activator.CreateInstance(typeof(TraceLog), nonPublic: true))
            {
                log.pointerSize = 8;
                var converter = new NettraceUniversalConverter();
                log.universalConverter = converter;
                var parser = new UniversalEventsTraceEventParser(source);
                TraceLog.IncompleteStack incomplete = null;
                CodeAddressIndex oldKernel = CodeAddressIndex.Invalid;
                parser.cpu += data =>
                {
                    if (incomplete == null && data.ProcessID == ReusePid && data.TimeStampQPC == 300)
                    {
                        var process = log.Processes.GetOrCreateProcess(data.ProcessID, data.TimeStampQPC);
                        var thread = log.Threads.GetOrCreateThread(data.ThreadID, data.TimeStampQPC, process);
                        incomplete = new TraceLog.IncompleteStack();
                        incomplete.Initialize(eventIndex, thread, EventIndex.Invalid, data.TimeStampQPC);
                        ulong address = Base + 0x40;
                        Assert.False(incomplete.LogKernelStackFragment(&address, 1, 8, data.TimeStampQPC, log));
                        oldKernel = incomplete.KernelStackFrames[0];
                    }
                };
                converter.BeforeProcess(log, source);
                source.Process();
                Assert.NotNull(incomplete);
                var newKernel = incomplete.KernelStackFrames[0];
                Assert.NotEqual(oldKernel, newKernel);
                Assert.Equal(Base + 0x40, log.CodeAddresses.Address(newKernel));
                Assert.Equal(0, log.CodeAddresses.codeAddresses[(int)oldKernel].InclusiveCount);
                Assert.Equal(1, log.CodeAddresses.codeAddresses[(int)newKernel].InclusiveCount);
            }
        }

        [Fact]
        public unsafe void SameTimeMappingRebindsPendingUserDefinitions()
        {
            using (var stream = new MemoryStream(BuildLifecycleNettrace(true, includeKernelSameTime: true)))
            using (var source = new EventPipeEventSource(stream))
            using (var log = (TraceLog)Activator.CreateInstance(typeof(TraceLog), nonPublic: true))
            {
                log.pointerSize = 8;
                var converter = new NettraceUniversalConverter();
                log.universalConverter = converter;
                var parser = new UniversalEventsTraceEventParser(source);
                var pending = new List<TraceLog.IncompleteStack>();
                CodeAddressIndex oldUser = CodeAddressIndex.Invalid;
                parser.cpu += data =>
                {
                    if (pending.Count == 0 && data.ProcessID == ReusePid && data.TimeStampQPC == 300)
                    {
                        var process = log.Processes.GetOrCreateProcess(data.ProcessID, data.TimeStampQPC);
                        var thread = log.Threads.GetOrCreateThread(data.ThreadID, data.TimeStampQPC, process);
                        for (int i = 0; i < 2; i++)
                        {
                            var incomplete = new TraceLog.IncompleteStack();
                            incomplete.Initialize((EventIndex)(10000 + i), thread, EventIndex.Invalid, data.TimeStampQPC);
                            incomplete.LogKernelStackFragment((ulong)(10 + i), log);
                            var address = log.CodeAddresses.GetOrCreateCodeAddressIndex(process, 0x12345000);
                            if (i == 0) { oldUser = address; }
                            Assert.Equal(oldUser, address);
                            var user = log.CallStacks.InternCallStackIndex(address, TraceCallStacks.GetRootForThread(thread.ThreadIndex));
                            incomplete.LogUserStackFragment(user, log, trackPendingUser: true);
                            pending.Add(incomplete);
                        }
                    }
                };
                converter.BeforeProcess(log, source);
                source.Process();
                Assert.Equal(2, pending.Count);
                var firstUser = log.CallStacks.CodeAddressIndex(pending[0].UserModeStackIndex);
                Assert.NotEqual(oldUser, firstUser);
                Assert.Equal(firstUser, log.CallStacks.CodeAddressIndex(pending[1].UserModeStackIndex));
                Assert.Equal(0, log.CodeAddresses.codeAddresses[(int)oldUser].InclusiveCount);
                Assert.Equal(2, log.CodeAddresses.codeAddresses[(int)firstUser].InclusiveCount);
                for (int i = 0; i < pending.Count; i++)
                {
                    pending[i].KernelModeStackKey = 0;
                    ulong kernel = Base + 0x40;
                    Assert.True(pending[i].LogKernelStackFragment(&kernel, 1, 8, 301, log));
                    var completed = log.GetCallStackIndexForEventIndex((EventIndex)(10000 + i));
                    Assert.Equal(firstUser, log.CallStacks.CodeAddressIndex(log.CallStacks.Caller(completed)));
                }
            }
        }

        [Fact]
        public void RejectedLiveStackDoesNotReplaceAcceptedStackAtMappingChange()
        {
            const EventIndex eventIndex = (EventIndex)10000;
            const EventIndex blockingEventIndex = (EventIndex)10001;
            using (var stream = new MemoryStream(BuildLifecycleNettrace(false)))
            using (var source = new EventPipeEventSource(stream))
            using (var log = (TraceLog)Activator.CreateInstance(typeof(TraceLog), nonPublic: true))
            {
                typeof(TraceLog).GetProperty("IsRealTime").SetValue(log, true);
                log.rawEventSourceToConvert = source;
                var converter = new NettraceUniversalConverter();
                log.universalConverter = converter;
                var parser = new UniversalEventsTraceEventParser(source);
                bool added = false;
                parser.cpu += data =>
                {
                    if (!added && data.ProcessID == ReusePid && data.TimeStampQPC == 300)
                    {
                        var process = log.Processes.GetOrCreateProcess(data.ProcessID, data.TimeStampQPC);
                        var thread = log.Threads.GetOrCreateThread(data.ThreadID, data.TimeStampQPC, process);
                        var root = TraceCallStacks.GetRootForThread(thread.ThreadIndex);
                        var accepted = log.CallStacks.InternCallStackIndex(
                            log.CodeAddresses.GetOrCreateCodeAddressIndex(process, Base + 0x41), root);
                        var rejected = log.CallStacks.InternCallStackIndex(
                            log.CodeAddresses.GetOrCreateCodeAddressIndex(process, Base + 0x42), root);
                        var first = new TraceLog.IncompleteStack();
                        first.Initialize(eventIndex, thread, EventIndex.Invalid, data.TimeStampQPC);
                        first.LogUserStackFragment(accepted, log);
                        var second = new TraceLog.IncompleteStack();
                        second.Initialize(eventIndex, thread, blockingEventIndex, data.TimeStampQPC);
                        second.LogUserStackFragment(rejected, log);
                        added = true;
                    }
                };
                converter.BeforeProcess(log, source);
                source.Process();
                Assert.True(added);
                var stack = log.GetCallStackIndexForEventIndex(eventIndex);
                Assert.Equal(Base + 0x41, log.CodeAddresses.Address(log.CallStacks.CodeAddressIndex(stack)));
                Assert.Equal(CallStackIndex.Invalid, log.GetCallStackIndexForCSwitchBlockingEventIndex(blockingEventIndex));
            }
        }

        [Fact]
        public async Task MappingCallbacksSynchronizeWithRecentStackClearing()
        {
            using (var stream = new MemoryStream(BuildLifecycleNettrace(true)))
            using (var source = new EventPipeEventSource(stream))
            using (var log = (TraceLog)Activator.CreateInstance(typeof(TraceLog), nonPublic: true))
            using (var arrived = new ManualResetEventSlim())
            using (var proceed = new ManualResetEventSlim())
            using (var mapped = new ManualResetEventSlim())
            {
                var beforeConverter = new UniversalSystemTraceEventParser(source);
                beforeConverter.ProcessMapping += _ =>
                {
                    arrived.Set();
                    proceed.Wait();
                };
                var converter = new NettraceUniversalConverter();
                converter.BeforeProcess(log, source);
                var afterConverter = new UniversalSystemTraceEventParser(source);
                afterConverter.ProcessMapping += _ => mapped.Set();
                Task processing = Task.Run(source.Process);
                bool arrivedInTime = false;
                bool mappedWhileLocked = false;
                bool completedInTime = false;
                try
                {
                    arrivedInTime = arrived.Wait(TimeSpan.FromSeconds(10));
                    if (arrivedInTime)
                    {
                        lock (log.UniversalMappingSyncRoot)
                        {
                            proceed.Set();
                            mappedWhileLocked = mapped.Wait(TimeSpan.FromMilliseconds(250));
                            converter.ClearRecentStacks();
                        }
                    }
                }
                finally
                {
                    proceed.Set();
                    if (!arrivedInTime)
                    {
                        source.StopProcessing();
                    }
                    completedInTime = await Task.WhenAny(processing, Task.Delay(TimeSpan.FromSeconds(10))) == processing;
                    if (!completedInTime)
                    {
                        source.StopProcessing();
                    }
                    await processing;
                }
                Assert.True(arrivedInTime);
                Assert.False(mappedWhileLocked);
                Assert.True(completedInTime);
                Assert.True(mapped.IsSet);
            }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void ModuleQueriesPreserveMappingLifetimesAfterEtlxRoundTrip(bool mappingFirst)
        {
            using (var stream = new MemoryStream(BuildLifecycleNettrace(mappingFirst, distinctModules: true)))
            using (var etlx = new MemoryStream())
            {
                TraceLog.CreateFromEventPipeEventSources(new EventPipeEventSource(stream),
                    new IOStreamStreamWriter(etlx, SerializationSettings.Default, leaveOpen: true), null);
                etlx.Position = 0;
                using (var log = new TraceLog(etlx))
                {
                    var process = log.Processes.GetProcess(ReusePid, 299);
                    Assert.NotNull(process);
                    var modules = process.LoadedModules;
                    ulong previousKey = 0;
                    bool previousManaged = false;
                    int moduleCount = 0;
                    foreach (var module in modules)
                    {
                        Assert.True(module.key >= previousKey);
                        bool managed = module is TraceManagedModule;
                        Assert.False(module.key == previousKey && previousManaged && !managed);
                        previousKey = module.key;
                        previousManaged = managed;
                        moduleCount++;
                    }
                    Assert.True(moduleCount > 0);
                    Assert.Equal("old.so", modules.GetModuleContainingAddress(Base + 0x40, 298).FilePath);
                    Assert.Equal("new.so", modules.GetModuleContainingAddress(Base + 0x40, 299).FilePath);
                    Assert.NotNull(modules.GetLoadedModule("old.so", 299.0));
                    Assert.Equal("new.so", modules.GetModuleContainingAddress(Base + 0x4f, 399).FilePath);
                    Assert.Equal("old.so", modules.GetModuleContainingAddress(Base + 0x50, 399).FilePath);
                    Assert.Equal("old.so", modules.GetModuleContainingAddress(Base + 0x5f, 399).FilePath);
                    Assert.Equal("new.so", modules.GetModuleContainingAddress(Base + 0x60, 399).FilePath);
                    Assert.Equal("old.so", modules.GetModuleContainingAddress(Base + 0xff, 399).FilePath);
                    Assert.Null(modules.GetModuleContainingAddress(Base + 0x100, 399));
                    Assert.NotNull(modules.GetLoadedModule("new.so", 399.0));
                    Assert.IsType<TraceLoadedModule>(modules.GetLoadedModule("new.so", 399.0, TraceLoadedModuleKind.Native));
                    Assert.IsType<TraceManagedModule>(modules.GetLoadedModule("new.so", 399.0, TraceLoadedModuleKind.Managed));
                    Assert.Equal(449, modules.GetLoadedModule("old.so", 399.0).UnloadTimeRelativeMSec);
                    Assert.Equal(499, modules.GetLoadedModule("new.so", 399.0).UnloadTimeRelativeMSec);
                    Assert.Null(modules.GetLoadedModule("old.so", 449.0));
                    Assert.Null(modules.GetModuleContainingAddress(Base + 0x50, 449));
                    Assert.Equal("new.so", modules.GetModuleContainingAddress(Base + 0x40, 449).FilePath);
                    Assert.Null(modules.GetModuleContainingAddress(Base + 0x40, 499));
                    Assert.Null(modules.GetLoadedModule("new.so", 499.0));
                    Assert.Null(modules.GetLoadedModule("new.so", 499.0, TraceLoadedModuleKind.Managed));
                    Assert.Null(modules.GetModuleContainingAddress(Base + 0x40, 599));
                    Assert.Null(modules.GetLoadedModule("UNKNOWN", 599.0));
                    Assert.Equal(649, modules.GetModuleContainingAddress(Base + 0x40, 649).LoadTimeRelativeMSec);
                    Assert.Equal(749, modules.GetModuleContainingAddress(Base + 0x40, 749).LoadTimeRelativeMSec);
                    Assert.NotNull(modules.GetModuleContainingAddress(Base + 0x40, 799));
                    Assert.Null(modules.GetModuleContainingAddress(Base + 0x40, 800));
                    Assert.NotNull(log.Processes.GetProcess(OtherPid, 699).LoadedModules.GetModuleContainingAddress(Base + 0x40, 699));
                    Assert.Null(log.Processes.GetProcess(OtherPid, 699).LoadedModules.GetModuleContainingAddress(Base + 0x40, 1000));
                    var last = log.Processes.GetProcess(30, 398).LoadedModules;
                    Assert.NotNull(last.GetModuleContainingAddress(ulong.MaxValue, 398));
                    Assert.Null(last.GetModuleContainingAddress(ulong.MaxValue, 399));
                    Assert.NotNull(last.GetModuleContainingAddress(ulong.MaxValue - 1, 399));
                }
            }
        }

        [Fact]
        public void SymbolsDoNotLeakAcrossProcessInstances()
        {
            var samples = GetLeafFrames(BuildLifecycleNettrace(true, includeNewProcessSymbols: false));
            AssertSample(samples, 40, 400, Base + 0x40, null);
            AssertSample(samples, ReusePid, 950, Base + 0x40, null);
            AssertSample(samples, OtherPid, 950, Base + 0x40, "other-process");
        }

        private static byte[] BuildLifecycleNettrace(bool mappingFirst, bool includeUnloads = true, bool includeNewProcessSymbols = true,
            bool distinctModules = false, bool includeClrMethod = false, bool includeAddressEvents = false,
            bool includeNativeSample = false, bool includeSeparateStack = false, bool sortedExit = false, bool highFrequency = false,
            bool includeSameTimeUnloads = false, bool includeFinalOverlays = false, bool unloadAtExit = false,
            bool reuseAtExit = false, bool includeSymbolMetadata = false, bool reuseThreadId = false,
            bool includeNativeReusedSample = false, bool includeKernelSameTime = false, bool includeNativeBeforeMapping = false,
            bool includeSampleBeforeExit = false, bool includeRundownSample = false)
        {
            const int unloadMetadataId = 5;
            const int exitMetadataId = 6;
            const int clrMethodMetadataId = 7;
            const int addressMetadataId = 8;
            const int stackWalkMetadataId = 10;
            const int mappingInfoMetadataId = 11;
            var writer = new TimeScopedEventPipeWriter();
            writer.WriteHeadersWithNonZeroSyncTime(highFrequency ? 1000000000 : 1000);
            writer.WriteMetadataBlock(
                new EventMetadata(ProcessCreateMetadataId, "Universal.System", "ProcessCreate", 1) { ProviderId = UniversalSystemProviderGuid },
                new EventMetadata(ProcessMappingMetadataId, "Universal.System", "ProcessMapping", 3) { ProviderId = UniversalSystemProviderGuid },
                new EventMetadata(ProcessSymbolMetadataId, "Universal.System", "ProcessSymbol", 4) { ProviderId = UniversalSystemProviderGuid },
                new EventMetadata(unloadMetadataId, "Universal.System", "ProcessMappingUnload", 6) { ProviderId = UniversalSystemProviderGuid },
                new EventMetadata(exitMetadataId, "Universal.System", "ProcessExit", 2) { ProviderId = UniversalSystemProviderGuid },
                new EventMetadata(clrMethodMetadataId, "Microsoft-Windows-DotNETRuntime", "MethodLoadVerbose", 143) { ProviderId = ClrTraceEventParser.ProviderGuid },
                new EventMetadata(addressMetadataId, "Test.Address", "Address", 77,
                    new MetadataParameter("Address", MetadataTypeCode.UInt64)) { ProviderId = AddressEventProviderGuid },
                new EventMetadata(stackWalkMetadataId, SampleProfilerTraceEventParser.ProviderName, "ThreadStackWalk", 1)
                    { ProviderId = SampleProfilerTraceEventParser.ProviderGuid },
                new EventMetadata(mappingInfoMetadataId, "Universal.System", "ProcessMappingMetadata", 5) { ProviderId = UniversalSystemProviderGuid },
                new EventMetadata(CpuSampleMetadataId, "Universal.Events", "cpu", 1,
                    new MetadataParameter("Value", MetadataTypeCode.VarUInt)) { ProviderId = UniversalEventsProviderGuid });
            writer.WriteThreadBlock(w =>
            {
                w.WriteThreadEntry(1, 100, ReusePid);
                w.WriteThreadEntry(2, 200, OtherPid);
                w.WriteThreadEntry(3, 300, 30);
                w.WriteThreadEntry(4, reuseThreadId ? 100 : 101, ReusePid);
                w.WriteThreadEntry(5, 400, 40);
                if (includeKernelSameTime) { w.WriteThreadEntry(6, 600, 0); }
            });
            ulong[] addresses = { Base, Base + 0x40, Base + 0x4f, Base + 0x50, Base + 0x5f, Base + 0x60, Base + 0x80, ulong.MaxValue - 1, ulong.MaxValue, 0x12345000, Base + 0x100 };
            writer.WriteBlock(5, w =>
            {
                w.Write(1);
                w.Write(addresses.Length);
                foreach (ulong address in addresses)
                {
                    w.Write(8);
                    w.Write(address);
                }
            });
            int sequenceNumber = 0;
            ulong nextSymbolId = 1;
            writer.WriteEventBlock(w =>
            {
                void Emit(long thread, int metadata, long time, int stack, Action<BinaryWriter> payload, bool sorted = false)
                {
                    w.WriteEventBlob(new WriteEventOptions
                    {
                        MetadataId = metadata, ThreadIndexOrId = thread, CaptureThreadIndexOrId = 1,
                        SequenceNumber = ++sequenceNumber, StackId = stack,
                        Timestamp = highFrequency ? time * 14199 + 141 : time, IsSorted = sorted,
                    }, payload);
                }
                void Sample(long thread, long time, params ulong[] values)
                {
                    foreach (ulong value in values)
                    {
                        Emit(thread, CpuSampleMetadataId, time, Array.IndexOf(addresses, value) + 1, bw => bw.WriteVarUInt(1));
                    }
                }
                void Map(long thread, long time, ulong id, ulong start, ulong end, string name)
                {
                    string fileName = distinctModules && thread == 1 && id == 1 ? "old.so" :
                        distinctModules && thread == 1 && id == 2 ? "new.so" :
                        distinctModules && thread == 1 && id == 3 ? "/memfd:doublemapper" : "[bpf]";
                    ulong metadataId = includeSymbolMetadata && thread == 1 && (id == 1 || id == 4) ? (id == 1 ? 1UL : 2UL) : 0;
                    Emit(thread, ProcessMappingMetadataId, time, 0, bw => WriteProcessMappingPayload(bw, id, start, end, fileName, metadataId));
                    if (name != null && !(distinctModules && thread == 1 && id == 1))
                    {
                        Emit(thread, ProcessSymbolMetadataId, time, 0, bw => WriteProcessSymbolPayload(bw, nextSymbolId++, id, start, end, name));
                    }
                }
                void Unload(long thread, long time, ulong id, ulong start, ulong end)
                {
                    if (includeUnloads)
                    {
                        Emit(thread, unloadMetadataId, time, 0, bw =>
                        {
                            bw.WriteVarUInt(id);
                            bw.WriteVarUInt(start);
                            bw.WriteVarUInt(end);
                        });
                    }
                }
                void AtTime(Action change, Action sample)
                {
                    if (mappingFirst) { change(); sample(); }
                    else { sample(); change(); }
                }

                Emit(1, ProcessCreateMetadataId, 100, 0, bw => WriteProcessCreatePayload(bw, "reuse"));
                Emit(2, ProcessCreateMetadataId, 100, 0, bw => WriteProcessCreatePayload(bw, "other"));
                Emit(3, ProcessCreateMetadataId, 100, 0, bw => WriteProcessCreatePayload(bw, "last"));
                Emit(5, ProcessCreateMetadataId, 100, 0, bw => WriteProcessCreatePayload(bw, "no-symbol"));
                if (includeNativeBeforeMapping)
                {
                    Sample(1, 150, Base + 0x40);
                }
                if (includeSymbolMetadata)
                {
                    void Metadata(ulong id, string buildId) => Emit(1, mappingInfoMetadataId, 100, 0, bw =>
                    {
                        bw.WriteVarUInt(id);
                        WriteShortUTF8String(bw, "{\"type\":\"ELF\",\"build_id\":\"" + buildId + "\"}");
                        WriteShortUTF8String(bw, "");
                    });
                    Metadata(1, "aaaaaaaa");
                    Metadata(2, "bbbbbbbb");
                }
                AtTime(() => Map(1, 200, 1, Base, Base + 0xff, "A"),
                    () =>
                    {
                        if (includeAddressEvents)
                        {
                            Emit(1, addressMetadataId, 200, 0, bw => bw.Write(Base + 0x40));
                        }
                    });
                Map(2, 200, 1, Base, Base + 0xff, "other-process");
                Map(3, 200, 1, ulong.MaxValue - 0xff, ulong.MaxValue, "last-byte");
                Map(5, 200, 1, Base, Base + 0xff, null);
                if (distinctModules)
                {
                    Sample(1, 299, Base + 0x40);
                }
                if (includeRundownSample)
                {
                    Sample(1, 299, Base + 0x100);
                }
                if (includeAddressEvents)
                {
                    Emit(1, addressMetadataId, 299, 0, bw => bw.Write(Base + 0x40));
                }
                if (includeKernelSameTime)
                {
                    Sample(1, 300, 0x12345000);
                    Map(6, 300, 9, Base, Base + 0xff, "kernel");
                    Map(1, 300, 8, 0x12345000, 0x123450ff, "user");
                }
                AtTime(() => Map(1, 300, 2, Base + 0x40, Base + 0x7f, "B"),
                    () =>
                    {
                        Sample(1, 300, Base, Base + 0x40, Base + 0x80);
                        if (includeAddressEvents)
                        {
                            Emit(1, addressMetadataId, 300, 0, bw => bw.Write(Base + 0x40));
                        }
                        if (includeSeparateStack)
                        {
                            Emit(1, CpuSampleMetadataId, 300, 0, bw => bw.WriteVarUInt(1));
                            Emit(1, stackWalkMetadataId, 300, 0, bw => bw.Write(Base + 0x41));
                        }
                    });
                if (distinctModules)
                {
                    Emit(1, ProcessSymbolMetadataId, 301, 0, bw => WriteProcessSymbolPayload(bw, nextSymbolId++, 1, Base, Base + 0xff, "A"));
                }
                Unload(1, 350, 999, 0, ulong.MaxValue);
                Unload(1, 350, 2, Base + 0x80, Base + 0xff);
                Sample(1, 399, Base + 0x50);
                Sample(3, 399, ulong.MaxValue);
                Sample(5, 400, Base + 0x40);
                AtTime(() =>
                    {
                        Unload(1, 400, 2, Base + 0x50, Base + 0x5f);
                        Unload(3, 400, 1, ulong.MaxValue, ulong.MaxValue);
                    },
                    () =>
                    {
                        Sample(1, 400, Base + 0x4f, Base + 0x50, Base + 0x5f, Base + 0x60);
                        Sample(3, 400, ulong.MaxValue - 1, ulong.MaxValue);
                    });
                AtTime(() => Unload(1, 450, 1, 0, ulong.MaxValue),
                    () => Sample(1, 450, Base, Base + 0x40, Base + 0x50));
                AtTime(() => Unload(1, 500, 2, 0, ulong.MaxValue),
                    () =>
                    {
                        Sample(1, 500, Base + 0x40);
                        if (includeAddressEvents)
                        {
                            Emit(1, addressMetadataId, 500, 0, bw => bw.Write(Base + 0x40));
                        }
                    });
                AtTime(() => Map(1, 600, 3, Base, Base + 0xff, "C"),
                    () => Sample(1, 600, Base + 0x40));
                AtTime(() =>
                    {
                        Unload(1, 650, 3, Base, Base + 0xff);
                        Map(1, 650, 5, Base, Base + 0xff, "replacement");
                    },
                    () => Sample(1, 650, Base + 0x40));
                if (includeSameTimeUnloads)
                {
                    Map(1, 675, 6, Base + 0x40, Base + 0x7f, "same-tick");
                    Unload(1, 675, 6, Base + 0x50, Base + 0x5f);
                    Map(1, 675, 7, Base + 0x80, Base + 0xff, "removed");
                    Unload(1, 675, 7, Base + 0x80, Base + 0xff);
                    Sample(1, 675, Base + 0x40, Base + 0x50, Base + 0x80);
                    Unload(1, 700, 6, Base, Base + 0xff);
                }
                AtTime(() => Unload(1, 700, 5, Base, Base + 0xff),
                    () => Sample(1, 700, Base + 0x40));
                Map(1, 750, 4, Base, Base + 0xff, "D");
                if (includeSampleBeforeExit)
                {
                    Sample(1, 799, Base + 0x40);
                }
                if (includeClrMethod)
                {
                    Sample(1, 799, 0x12345000);
                    Emit(1, clrMethodMetadataId, 799, 0, bw =>
                    {
                        bw.Write((long)1); bw.Write((long)2); bw.Write((long)0x12345000);
                        bw.Write(64); bw.Write(0); bw.Write((int)Microsoft.Diagnostics.Tracing.Parsers.Clr.MethodFlags.Jitted);
                        bw.Write(System.Text.Encoding.Unicode.GetBytes("Example\0ClrMethod\0()\0"));
                    });
                }
                if (unloadAtExit)
                {
                    Unload(1, 800, 4, Base + 0x50, Base + 0x5f);
                    Sample(1, 800, Base + 0x40, Base + 0x50);
                }
                else
                {
                    Sample(1, 800, Base + 0x40);
                }
                Emit(1, exitMetadataId, 800, 0, bw => { }, sortedExit);
                if (!reuseAtExit)
                {
                    Sample(1, 850, Base + 0x40);
                }
                long reuseTime = reuseAtExit ? 800 : 900;
                Emit(4, ProcessCreateMetadataId, reuseTime, 0, bw => WriteProcessCreatePayload(bw, "new"));
                Map(4, reuseTime, 1, Base, Base + 0xff, includeNewProcessSymbols ? "new-process" : null);
                if (reuseAtExit)
                {
                    Sample(4, reuseTime, Base + 0x50);
                }
                Sample(4, 950, Base + 0x40);
                Sample(2, 950, Base + 0x40);
                if (includeNativeReusedSample)
                {
                    Unload(2, 960, 1, 0, ulong.MaxValue);
                    Sample(2, 960, Base + 0x40);
                    Sample(2, 970, Base + 0x40);
                }
                if (includeNativeSample)
                {
                    Sample(2, 950, 0x12345000);
                }
                if (includeFinalOverlays)
                {
                    Map(2, 960, 2, Base + 0x40, Base + 0x5f, "early-overlay");
                    Map(2, 960, 3, Base + 0x5f, Base + 0x80, "late-overlay");
                    Sample(2, 960, Base, Base + 0x40, Base + 0x50, Base + 0x5f, Base + 0x80);
                }
            });
            writer.WriteEndBlock();
            return writer.ToArray();
        }

        private static void AssertSample(List<(int pid, long time, ulong address, string method, string module)> samples,
            int pid, long time, ulong address, string expectedMethod, string expectedModule = null)
        {
            var sample = samples.Find(s => s.pid == pid && s.time == time && s.address == address);
            Assert.True(sample.pid == pid, $"Missing sample pid={pid} time={time} address=0x{address:x}");
            Assert.True(expectedMethod == sample.method,
                $"pid={pid} time={time} address=0x{address:x}: expected method '{expectedMethod}', got '{sample.method}'");
            if (expectedModule != null)
            {
                Assert.True(expectedModule == sample.module,
                    $"pid={pid} time={time} address=0x{address:x}: expected module '{expectedModule}', got '{sample.module}'");
            }
        }

        /// <summary>
        /// Converts the nettrace to ETLX and returns the leaf frame of every cpu sample.  Times are in QPC
        /// ticks, which equal the timestamps written by <see cref="BuildNettrace"/>.
        /// </summary>
        private static List<(int pid, long time, ulong address, string method, string module)> GetLeafFrames(byte[] nettrace)
        {
            var result = new List<(int, long, ulong, string, string)>();
            using (MemoryStream nettraceStream = new MemoryStream(nettrace))
            {
                TraceEventDispatcher eventSource = new EventPipeEventSource(nettraceStream);
                using (MemoryStream etlxStream = new MemoryStream())
                {
                    TraceLog.CreateFromEventPipeEventSources(
                        eventSource,
                        new IOStreamStreamWriter(etlxStream, SerializationSettings.Default, leaveOpen: true),
                        null);

                    etlxStream.Position = 0;
                    using (TraceLog traceLog = new TraceLog(etlxStream))
                    {
                        Assert.Equal(0, traceLog.EventsLost);
                        foreach (TraceEvent data in traceLog.Events)
                        {
                            if (data.ProviderName != "Universal.Events")
                            {
                                continue;
                            }

                            TraceCallStack callStack = data.CallStack();
                            Assert.NotNull(callStack);
                            TraceCodeAddress codeAddress = callStack.CodeAddress;
                            string method = codeAddress.Method?.FullMethodName;
                            result.Add((data.ProcessID, data.TimeStampQPC, codeAddress.Address, method, codeAddress.ModuleName));
                        }
                    }
                }
            }

            return result;
        }

        /// <summary>
        /// Builds the scenario.  Process 10: A loaded at 200, unloaded (tombstone) at 400, B loaded at 600.
        /// Process 20: A loaded at 200. Mapping IDs are reused across processes while symbol IDs are trace-wide.
        /// </summary>
        private static byte[] BuildNettrace(bool mappingsBeforeSamplesAtSameTime)
        {
            var writer = new TimeScopedEventPipeWriter();
            writer.WriteHeadersWithNonZeroSyncTime();

            writer.WriteMetadataBlock(
                new EventMetadata(ProcessCreateMetadataId, "Universal.System", "ProcessCreate", ProcessCreateEventId) { ProviderId = UniversalSystemProviderGuid },
                new EventMetadata(ProcessMappingMetadataId, "Universal.System", "ProcessMapping", ProcessMappingEventId) { ProviderId = UniversalSystemProviderGuid },
                new EventMetadata(ProcessSymbolMetadataId, "Universal.System", "ProcessSymbol", ProcessSymbolEventId) { ProviderId = UniversalSystemProviderGuid },
                new EventMetadata(CpuSampleMetadataId, "Universal.Events", "cpu", CpuSampleEventId,
                    new MetadataParameter("Value", MetadataTypeCode.VarUInt)) { ProviderId = UniversalEventsProviderGuid });

            writer.WriteThreadBlock(w =>
            {
                w.WriteThreadEntry(ReuseThreadIndex, 100, ReusePid);
                w.WriteThreadEntry(OtherThreadIndex, 200, OtherPid);
            });

            // One single-frame stack per sampled address; stack id N + 1 is the address at offsets[N].
            ulong[] offsets = { 0x0, 0x40, 0x80, 0xff, 0x100 };
            writer.WriteBlock(5 /* BlockKind.StackBlock */, w =>
            {
                w.Write(1);
                w.Write(offsets.Length);
                foreach (ulong offset in offsets)
                {
                    w.Write(8);
                    w.Write(Base + offset);
                }
            });
            int StackFor(ulong offset) => Array.IndexOf(offsets, offset) + 1;

            int sequenceNumber = 0;
            ulong nextSymbolId = 1;
            writer.WriteEventBlock(w =>
            {
                void Emit(long threadIndex, int metadataId, long timestamp, int stackId, Action<BinaryWriter> payload)
                {
                    w.WriteEventBlob(new WriteEventOptions
                    {
                        MetadataId = metadataId,
                        ThreadIndexOrId = threadIndex,
                        CaptureThreadIndexOrId = ReuseThreadIndex,
                        SequenceNumber = ++sequenceNumber,
                        StackId = stackId,
                        Timestamp = timestamp,
                    }, payload);
                }

                void Sample(long threadIndex, long timestamp, ulong offset) =>
                    Emit(threadIndex, CpuSampleMetadataId, timestamp, StackFor(offset), bw => bw.WriteVarUInt(1));

                void Mapping(long threadIndex, long timestamp, ulong id, ulong lastOffset, string fileName) =>
                    Emit(threadIndex, ProcessMappingMetadataId, timestamp, 0, bw => WriteProcessMappingPayload(bw, id, Base, Base + lastOffset, fileName));

                void Symbol(long threadIndex, long timestamp, ulong mappingId, ulong lastOffset, string name) =>
                    Emit(threadIndex, ProcessSymbolMetadataId, timestamp, 0, bw => WriteProcessSymbolPayload(bw, nextSymbolId++, mappingId, Base, Base + lastOffset, name));

                // Emits the mapping (and its symbol, if any) and the samples at the same timestamp in the requested order.
                void AtSameTime(Action mapping, Action samples)
                {
                    if (mappingsBeforeSamplesAtSameTime)
                    {
                        mapping();
                        samples();
                    }
                    else
                    {
                        samples();
                        mapping();
                    }
                }

                Emit(ReuseThreadIndex, ProcessCreateMetadataId, 100, 0, bw => WriteProcessCreatePayload(bw, "reuse"));
                Emit(OtherThreadIndex, ProcessCreateMetadataId, 100, 0, bw => WriteProcessCreatePayload(bw, "other"));

                // Like real producers, map the kernel address space in process 20; BPF programs are mapped over parts
                // of it.  Process 10 has no mapping covering the programs before the first one is loaded.
                Emit(OtherThreadIndex, ProcessMappingMetadataId, 100, 0, bw => WriteProcessMappingPayload(bw, 100, KernelStart, ulong.MaxValue, "vmlinux"));

                Sample(ReuseThreadIndex, 150, 0x40);
                Sample(OtherThreadIndex, 150, 0x40);

                AtSameTime(
                    () =>
                    {
                        Mapping(ReuseThreadIndex, 200, 1, 0xff, "[bpf]");
                        Symbol(ReuseThreadIndex, 200, 1, 0xff, "progA");
                        Mapping(OtherThreadIndex, 200, 1, 0xff, "[bpf]");
                        Symbol(OtherThreadIndex, 200, 1, 0xff, "progA");
                    },
                    () => Sample(ReuseThreadIndex, 200, 0x0));

                Sample(ReuseThreadIndex, 300, 0xff);
                Sample(ReuseThreadIndex, 300, 0x100);

                AtSameTime(
                    () => Mapping(ReuseThreadIndex, 400, 2, 0xff, "vmlinux"),
                    () => Sample(ReuseThreadIndex, 400, 0x40));

                Sample(ReuseThreadIndex, 500, 0x40);

                AtSameTime(
                    () =>
                    {
                        Mapping(ReuseThreadIndex, 600, 3, 0x7f, "[bpf]");
                        Symbol(ReuseThreadIndex, 600, 3, 0x7f, "progB");
                    },
                    () => Sample(ReuseThreadIndex, 600, 0x40));

                Sample(ReuseThreadIndex, 700, 0x80);
                Sample(OtherThreadIndex, 700, 0x40);
                Sample(OtherThreadIndex, 700, 0x80);
            });

            writer.WriteEndBlock();
            return writer.ToArray();
        }

        /// <summary>
        /// ProcessCreate payload: NamespaceId (VarUInt), Name (ushort-prefixed UTF8), NamespaceName (ushort-prefixed UTF8).
        /// </summary>
        private static void WriteProcessCreatePayload(BinaryWriter writer, string name)
        {
            writer.WriteVarUInt(0);
            WriteShortUTF8String(writer, name);
            WriteShortUTF8String(writer, "");
        }

        /// <summary>
        /// ProcessMapping payload: Id, StartAddress, EndAddress (inclusive), FileOffset (VarUInts),
        /// FileName (ushort-prefixed UTF8), MetadataId (VarUInt).
        /// </summary>
        private static void WriteProcessMappingPayload(BinaryWriter writer, ulong id, ulong startAddress, ulong endAddress, string fileName, ulong metadataId = 0)
        {
            writer.WriteVarUInt(id);
            writer.WriteVarUInt(startAddress);
            writer.WriteVarUInt(endAddress);
            writer.WriteVarUInt(0);
            WriteShortUTF8String(writer, fileName);
            writer.WriteVarUInt(metadataId);
        }

        /// <summary>
        /// ProcessSymbol payload: Id, MappingId, StartAddress, EndAddress (inclusive) (VarUInts), Name (ushort-prefixed UTF8).
        /// </summary>
        private static void WriteProcessSymbolPayload(BinaryWriter writer, ulong id, ulong mappingId, ulong startAddress, ulong endAddress, string name)
        {
            writer.WriteVarUInt(id);
            writer.WriteVarUInt(mappingId);
            writer.WriteVarUInt(startAddress);
            writer.WriteVarUInt(endAddress);
            WriteShortUTF8String(writer, name);
        }

        private static void WriteShortUTF8String(BinaryWriter writer, string value)
        {
            byte[] utf8 = System.Text.Encoding.UTF8.GetBytes(value);
            writer.Write((ushort)utf8.Length);
            writer.Write(utf8);
        }

        /// <summary>
        /// V6 nettrace writer with a non-zero syncTimeQPC and a QPC frequency of 1000 so that relative times
        /// can be computed without tripping assertions.
        /// </summary>
        private sealed class TimeScopedEventPipeWriter : EventPipeWriterV6
        {
            public void WriteHeadersWithNonZeroSyncTime(long qpcFrequency = 1000)
            {
                _writer.WriteNetTraceHeaderV6OrGreater(6, 0);
                _writer.WriteBlockV6OrGreater(1 /* BlockKind.Trace */, w =>
                {
                    DateTime now = new DateTime(2025, 2, 3, 4, 5, 6);
                    w.Write((short)now.Year);
                    w.Write((short)now.Month);
                    w.Write((short)now.DayOfWeek);
                    w.Write((short)now.Day);
                    w.Write((short)now.Hour);
                    w.Write((short)now.Minute);
                    w.Write((short)now.Second);
                    w.Write((short)now.Millisecond);
                    w.Write((long)1);           // syncTimeQPC
                    w.Write(qpcFrequency);      // qpcFreq
                    w.Write(8);                 // pointer size
                    w.Write(0);                 // key/value pair count
                });
            }

        }

        private sealed class AddressFieldTraceData : TraceEvent
        {
            public AddressFieldTraceData() : base(77, 0, "Address", Guid.Empty, 0, "Info", AddressEventProviderGuid, "Test.Address")
            {
                Target = (Action<AddressFieldTraceData>)(_ => { });
            }

            public override string[] PayloadNames => new[] { "Address" };
            public override object PayloadValue(int index) => GetAddressAt(0);
            protected internal override Delegate Target { get; set; }
            protected internal override void Dispatch() => ((Action<AddressFieldTraceData>)Target)(this);
            internal override bool LogCodeAddresses(Func<TraceEvent, ulong, bool> callback) => callback(this, GetAddressAt(0));
        }
    }
}
