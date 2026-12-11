//     Copyright (c) Microsoft Corporation.  All rights reserved.
using FastSerialization;
using Microsoft.Diagnostics.Tracing.Compatibility;
using Microsoft.Diagnostics.Tracing.Session;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;

namespace Microsoft.Diagnostics.Tracing.Parsers
{
    /// <summary>
    /// Options for RegisteredTraceEventParser.GetManifestForRegisteredProvider.
    /// </summary>
    [Flags]
    public enum ManifestGenerationOptions
    {
        /// <summary>
        /// The basic manifest, sufficient for most providers.
        /// </summary>
        None = 0,
        /// <summary>
        /// All of the Include options.
        /// </summary>
        IncludeAll = 0xFFFF,
        /// <summary>
        /// A manifest written for the message compiler (mc.exe).  Its event, task and opcode names can differ from those
        /// the other options give.
        /// </summary>
        GenerateValidManifest = unchecked((int)0x80000000),
        /// <summary>
        /// All of the options.
        /// </summary>
        FullValidManifest = ~0,
    }

    /// <summary>
    /// RegisteredTraceEventParser uses the standard windows provider database (TDH, what gets registered with wevtutil)
    /// to find the names of events and fields of the events).   
    /// </summary>
    public sealed unsafe class RegisteredTraceEventParser : ExternalTraceEventParser
    {
        /// <summary>
        /// Create a new RegisteredTraceEventParser and attach it to the given TraceEventSource
        /// </summary>
        public RegisteredTraceEventParser(TraceEventSource source, bool dontRegister = false)
            : base(source, dontRegister)
        {

#if !DOTNET_V35
            var symbolSource = new SymbolTraceEventParser(source);

            symbolSource.MetaDataEventInfo += delegate (EmptyTraceData data)
            {
                DynamicTraceEventData template = (new RegisteredTraceEventParser.TdhEventParser((byte*)data.userData, data.EventDataLength, null, MapTable)).ParseEventMetaData();

                // Uncomment this if you want to see the template in the debugger at this point
                // template.source = data.source;
                // template.eventRecord = data.eventRecord;
                // template.userData = data.userData;  
                if (template != null)
                {
                    m_state.m_templates[template] = template;
                }
            };

            // Try to parse bitmap and value map information.  
            symbolSource.MetaDataEventMapInfo += delegate (EmptyTraceData data)
            {
                try
                {
                    if (data.EventDataLength >= sizeof(Guid))
                    {
                        Guid providerID = *((Guid*)data.userData);
                        byte* eventInfoBuffer = (byte*)(data.userData + sizeof(Guid));
                        int eventInfoBufferLength = data.EventDataLength - sizeof(Guid);
                        RegisteredTraceEventParser.EVENT_MAP_INFO* eventInfo = (RegisteredTraceEventParser.EVENT_MAP_INFO*)eventInfoBuffer;
                        IDictionary<long, string> map = RegisteredTraceEventParser.TdhEventParser.ParseMap(eventInfo, eventInfoBuffer, eventInfoBufferLength);
                        string mapName;
                        if (map != null && RegisteredTraceEventParser.TdhEventParser.TryReadMapName(eventInfo, eventInfoBuffer, eventInfoBufferLength, out mapName))
                        {
                            MapTable.Add(new MapKey(providerID, mapName), map);
                        }
                    }
                }
                catch (Exception) { };
            };

#endif


        }

        /// <summary>
        /// Given a provider name that has been registered with the operating system, get
        /// a string representing the ETW manifest for that provider.    Note that this
        /// manifest is not as rich as the original source manifest because some information
        /// is not actually compiled into the binary manifest that is registered with the OS.  
        /// </summary>
        public static string GetManifestForRegisteredProvider(string providerName)
        {
            return GetManifestForRegisteredProvider(providerName, ManifestGenerationOptions.None);
        }
        /// <summary>
        /// Given a provider name that has been registered with the operating system, get
        /// a string representing the ETW manifest for that provider.    Note that this
        /// manifest is not as rich as the original source manifest because some information
        /// is not actually compiled into the binary manifest that is registered with the OS.
        /// </summary>
        /// <param name="providerName">The name of the provider.</param>
        /// <param name="options">How to generate the manifest.</param>
        public static string GetManifestForRegisteredProvider(string providerName, ManifestGenerationOptions options)
        {
            var providerGuid = TraceEventProviders.GetProviderGuidByName(providerName);
            if (providerGuid == Guid.Empty)
            {
                throw new ApplicationException("Could not find provider with name " + providerName);
            }

            return GetManifestForRegisteredProvider(providerGuid, options);
        }
        /// <summary>
        /// Given a provider GUID that has been registered with the operating system, get
        /// a string representing the ETW manifest for that provider.    Note that this
        /// manifest is not as rich as the original source manifest because some information
        /// is not actually compiled into the binary manifest that is registered with the OS.  
        /// </summary>
        public static string GetManifestForRegisteredProvider(Guid providerGuid)
        {
            return GetManifestForRegisteredProvider(providerGuid, ManifestGenerationOptions.None);
        }
        /// <summary>
        /// Given a provider GUID that has been registered with the operating system, get
        /// a string representing the ETW manifest for that provider.    Note that this
        /// manifest is not as rich as the original source manifest because some information
        /// is not actually compiled into the binary manifest that is registered with the OS.
        /// </summary>
        /// <param name="providerGuid">The GUID of the provider.</param>
        /// <param name="options">How to generate the manifest.</param>
        public static string GetManifestForRegisteredProvider(Guid providerGuid, ManifestGenerationOptions options)
        {
            bool validManifest = (options & ManifestGenerationOptions.GenerateValidManifest) != 0;
            int buffSize = 84000;       // Still in the small object heap.  
            var buffer = new byte[buffSize]; // Still in the small object heap.
            byte* enumBuffer = null;
            // Reused for each event version read with TdhGetAllEventsInformation; freed with enumBuffer.
            byte* versionBuffer = null;
            int versionBufferSize = 128 * 1024;

            TraceEventNativeMethods.EVENT_RECORD eventRecord = new TraceEventNativeMethods.EVENT_RECORD();
            eventRecord.EventHeader.ProviderId = providerGuid;

            // We keep events of a given event number together in the output (pre-rendered XML fragments)
            string providerName = null;
            SortedDictionary<int, List<string>> events = new SortedDictionary<int, List<string>>();
            // We keep tasks separated by task ID
            SortedDictionary<int, TaskInfo> tasks = new SortedDictionary<int, TaskInfo>();
            // In a valid manifest, the opcodes declared for the whole provider rather than inside a task, by value: those of
            // events without a task, and provider-level opcodes used by events with a task.
            SortedDictionary<int, OpcodeInfo> providerOpcodes = new SortedDictionary<int, OpcodeInfo>();
            // In a valid manifest, the event symbols used so far, and the id of the event that has each.
            Dictionary<string, int> symbolNames = new Dictionary<string, int>();
            // Templates: KEY is the rendered XML content of the template fields, VALUE is the template name
            Dictionary<string, string> templateIntern = new Dictionary<string, string>(8);

            // Maps: KEY is the map name, VALUE is rendered map XML
            Dictionary<string, string> enumIntern = new Dictionary<string, string>();
            // Maps: KEY is the map name, VALUE is the display name for the map attribute
            Dictionary<string, string> enumDisplayNames = new Dictionary<string, string>();
            List<KeyValuePair<string, string>> enumLocalizations = new List<KeyValuePair<string, string>>();

            // Track emitted string IDs to prevent duplicates in the stringTable
            HashSet<string> emittedStringIds = new HashSet<string>();

            // Any task names used so far 
            Dictionary<string, int> taskNames = new Dictionary<string, int>();
            // Any opcodes used so far 
            Dictionary<string, int> opcodeNames = new Dictionary<string, int>();
            // This ensures that we have unique event names. 
            Dictionary<string, int> eventNames = new Dictionary<string, int>();
            // The manifest names and messages of the provider's tasks and opcodes, keyed by the value GetProviderFieldName
            // looks up (a task is below 0x10000, an opcode is (opcode << 16) | task).  Each is null when there is none.
            Dictionary<ulong, KeyValuePair<string, string>> fieldNames = new Dictionary<ulong, KeyValuePair<string, string>>();

            SortedDictionary<ulong, string> keywords = new SortedDictionary<ulong, string>();
            // In a valid manifest, the keywords' messages (display text), keyed by mask.  Without one, a keyword's
            // message is its name.
            Dictionary<ulong, string> keywordMessages = new Dictionary<ulong, string>();
            List<ProviderDataItem> keywordsItems = TraceEventProviders.GetProviderKeywords(providerGuid);
            if (keywordsItems != null)
            {
                foreach (var keywordItem in keywordsItems)
                {
                    // Skip the reserved keywords.   
                    if (keywordItem.Value >= 0x1000000000000UL)
                    {
                        continue;
                    }

                    // In a valid manifest, a keyword without a usable name is named below.
                    if (validManifest)
                    {
                        string keywordName = MakeLegalName(keywordItem.Name);
                        keywords[keywordItem.Value] = keywordName.Length != 0 ? keywordName : null;
                    }
                    else
                    {
                        keywords[keywordItem.Value] = MakeLegalIdentifier(keywordItem.Name);
                    }

                    // TDH appends a space to the message.
                    string keywordMessage = keywordItem.Description.Trim();
                    if (validManifest && keywordMessage.Length != 0)
                    {
                        keywordMessages[keywordItem.Value] = keywordMessage;
                    }
                }
            }

            // In a valid manifest, keyword names are unique.  The provider's names are taken first, then a keyword
            // without a name gets the name GetKeywordStr gives keywords the provider does not declare (keyword_<mask>).
            HashSet<string> keywordNameSet = null;
            if (validManifest)
            {
                keywordNameSet = new HashSet<string>();
                var masks = new List<ulong>(keywords.Keys);
                foreach (var mask in masks)
                {
                    if (keywords[mask] != null)
                    {
                        keywords[mask] = MakeUniqueName(keywords[mask], mask.ToString("x"), keywordNameSet);
                    }
                }
                foreach (var mask in masks)
                {
                    if (keywords[mask] == null)
                    {
                        keywords[mask] = MakeUniqueName("keyword_" + mask.ToString("x"), mask.ToString("x"), keywordNameSet);
                    }
                }
            }

            // In a valid manifest, the levels the provider declares itself (16 and above; winmeta.xml defines 0-15), and
            // any other level an event uses (see GetLevelName).  KEY is the level, VALUE is its name and message.  Level
            // names are unique: the provider's names are taken first, then a level without one is named level_<value>.
            SortedDictionary<int, KeyValuePair<string, string>> providerLevels = new SortedDictionary<int, KeyValuePair<string, string>>();
            HashSet<string> levelNameSet = new HashSet<string>();
            if (validManifest)
            {
                List<ProviderDataItem> levelItems;
                try
                {
                    levelItems = TraceEventProviders.GetProviderLevels(providerGuid);
                }
                catch (InvalidOperationException)
                {
                    // Without the provider's levels, its events' levels get generated names.
                    levelItems = new List<ProviderDataItem>();
                }

                var unnamedLevels = new List<KeyValuePair<int, string>>();
                foreach (var levelItem in levelItems)
                {
                    if (levelItem.Value < 16 || byte.MaxValue < levelItem.Value)
                    {
                        continue;
                    }

                    int levelValue = (int)levelItem.Value;
                    // TDH appends a space to the message.
                    string levelMessage = levelItem.Description.Trim();
                    string levelName = MakeLegalName(levelItem.Name);
                    if (levelName.Length == 0)
                    {
                        unnamedLevels.Add(new KeyValuePair<int, string>(levelValue, levelMessage));
                        continue;
                    }

                    levelName = MakeUniqueName(levelName, levelValue.ToString(), levelNameSet);
                    providerLevels[levelValue] = new KeyValuePair<string, string>(levelName, levelMessage.Length != 0 ? levelMessage : levelName);
                }
                foreach (var unnamedLevel in unnamedLevels)
                {
                    string levelName = MakeUniqueName("level_" + unnamedLevel.Key.ToString(), unnamedLevel.Key.ToString(), levelNameSet);
                    providerLevels[unnamedLevel.Key] = new KeyValuePair<string, string>(levelName, unnamedLevel.Value.Length != 0 ? unnamedLevel.Value : levelName);
                }
            }

            // XmlWriter settings for rendering XML fragments during enumeration
            var fragmentSettings = new XmlWriterSettings
            {
                ConformanceLevel = ConformanceLevel.Fragment,
                OmitXmlDeclaration = true
            };

            int status;

            for (; ; )
            {
                int size = buffer.Length;
                status = TdhEnumerateManifestProviderEvents(eventRecord.EventHeader.ProviderId, buffer, ref size);
                if (status != 122 || 2_000_000 < size) // 122 == Insufficient buffer keep it under 2Meg
                {
                    break;
                }

                buffer = new byte[size];
            }

            try
            {
                if (status == 0)
                {
                    const int NumberOfEventsOffset = 0;
                    const int FirstDescriptorOffset = 8;
                    int eventCount = BitConverter.ToInt32(buffer, NumberOfEventsOffset);
                    var descriptors = new EVENT_DESCRIPTOR[eventCount];
                    fixed (EVENT_DESCRIPTOR* pDescriptors = descriptors)
                    {
                        Marshal.Copy(buffer, FirstDescriptorOffset, (IntPtr)pDescriptors, descriptors.Length * sizeof(EVENT_DESCRIPTOR));
                    }

                    // Events in the win:EventlogClassic keyword keep their Event Log message ids (Severity|Facility|Code).
                    // mc.exe packs them into the descriptor's Id (bits 0-15), Version (bits 16-23) and Opcode (bits 24-31),
                    // so a manifest can declare two events with the same Id and Version, e.g. MSDTC 0x8000D01A and
                    // 0xC000D01A. TdhGetManifestEventInformation looks events up by Id and Version only and returns the
                    // first event's fields for both; TdhGetAllEventsInformation returns every event of a version with its
                    // own metadata. So use the latter for the versions that contain classic events.
                    var classicVersions = new HashSet<byte>();
                    foreach (var descriptor in descriptors)
                    {
                        if ((descriptor.Keyword & WINEVENT_KEYWORD_EVENTLOG_CLASSIC) != 0)
                        {
                            classicVersions.Add(descriptor.Version);
                        }
                    }

                    // The descriptors are grouped by version, so each of those versions is read once, when the loop reaches it.
                    var versionEventInfos = new Dictionary<EVENT_DESCRIPTOR, IntPtr>();
                    int loadedVersion = -1;
                    int versionFilledSize = 0;      // The bytes of versionBuffer that TdhGetAllEventsInformation filled.

                    foreach (var descriptor in descriptors)
                    {
                        if (descriptor.Version != loadedVersion && classicVersions.Contains(descriptor.Version))
                        {
                            loadedVersion = descriptor.Version;
                            versionFilledSize = GetAllEventsInformation(providerGuid, descriptor.Version, ref versionBuffer, ref versionBufferSize, versionEventInfos);
                        }

                        IntPtr versionEventInfo;
                        int manifestFilledSize = 0;     // The bytes of buffer that TdhGetManifestEventInformation filled.
                        if (!versionEventInfos.TryGetValue(descriptor, out versionEventInfo))
                        {
                            for (; ; )
                            {
                                manifestFilledSize = buffer.Length;
                                status = TdhGetManifestEventInformation(eventRecord.EventHeader.ProviderId, descriptor, buffer, ref manifestFilledSize);
                                if (status != 122 || 2_000_000 < manifestFilledSize) // 122 == Insufficient buffer keep it under 2Meg
                                {
                                    break;
                                }

                                buffer = new byte[manifestFilledSize];
                            }

                            if (status != 0)
                            {
                                continue;
                            }
                        }

                        fixed (byte* manifestEventInfoBuff = buffer)
                        {
                            byte* eventInfoBuff = versionEventInfo != IntPtr.Zero ? (byte*)versionEventInfo : manifestEventInfoBuff;
                            // The bytes from eventInfoBuff to the end of what TDH filled.  GetAllEventsInformation keeps
                            // only TRACE_EVENT_INFOs that pass ValidateEventInfo within its filled bytes, so only those from
                            // TdhGetManifestEventInformation are validated here.
                            int eventInfoLength = versionEventInfo != IntPtr.Zero ?
                                versionFilledSize - (int)(eventInfoBuff - versionBuffer) : Math.Min(manifestFilledSize, buffer.Length);
                            var eventInfo = (TRACE_EVENT_INFO*)eventInfoBuff;
                            if (versionEventInfo == IntPtr.Zero && !TdhEventParser.ValidateEventInfo(eventInfo, eventInfoLength))
                            {
                                continue;
                            }
                            EVENT_PROPERTY_INFO* propertyInfos = &eventInfo->EventPropertyInfoArray;

                            if (providerName == null)
                            {
                                if (eventInfo->ProviderNameOffset != 0)
                                {
                                    providerName = new string((char*)(&eventInfoBuff[eventInfo->ProviderNameOffset]));
                                }
                                else
                                {
                                    providerName = "provider(" + eventInfo->ProviderGuid.ToString() + ")";
                                }
                            }

                            // Compute task name.  TRACE_EVENT_INFO has the task's message when it has one, which is display
                            // text (localized, and often not an identifier), so a valid manifest uses the task's name from
                            // the manifest.
                            string taskName = null;
                            string taskMessage = null;
                            if (!validManifest)
                            {
                                if (eventInfo->TaskNameOffset != 0)
                                {
                                    string taskText = ReadEventInfoString(eventInfoBuff, eventInfo->TaskNameOffset, eventInfoLength);
                                    if (taskText != null)
                                    {
                                        taskName = MakeLegalIdentifier(taskText);
                                    }
                                }
                            }
                            else
                            {
                                string taskFieldName = GetProviderFieldName(providerGuid, fieldNames, TraceEventNativeMethods.EVENT_FIELD_TYPE.EventTaskInformation,
                                    eventInfo->EventDescriptor.Task, out taskMessage);
                                string taskText = ReadEventInfoString(eventInfoBuff, eventInfo->TaskNameOffset, eventInfoLength);
                                if (taskFieldName != null)
                                {
                                    taskName = MakeLegalName(taskFieldName);
                                    if (taskName.Length == 0)
                                    {
                                        taskName = null;
                                    }
                                }

                                // The task's display text is its message, not its name, which it need not be valid as.
                                if (taskMessage == null && taskText != null && taskText.Trim().Length != 0)
                                {
                                    taskMessage = taskText.Trim();
                                }
                            }
                            bool hasTaskName = taskName != null;
                            if (taskName == null)
                            {
                                taskName = "task_" + eventInfo->EventDescriptor.Task.ToString();
                            }

                            // Ensure task name is unique.  
                            int taskNumForName;
                            TaskInfo declaredTask;
                            if (validManifest && tasks.TryGetValue(eventInfo->EventDescriptor.Task, out declaredTask))
                            {
                                // A task is declared once, so every event in it refers to it by that declaration's name.
                                taskName = declaredTask.Name;
                            }
                            else if (taskNames.TryGetValue(taskName, out taskNumForName) && taskNumForName != eventInfo->EventDescriptor.Task)
                            {
                                taskName = taskName + "_" + eventInfo->EventDescriptor.Task.ToString();

                                // In a valid manifest, that name too must be one no other task has.
                                while (validManifest && taskNames.TryGetValue(taskName, out taskNumForName) && taskNumForName != eventInfo->EventDescriptor.Task)
                                {
                                    taskName = taskName + "_" + eventInfo->EventDescriptor.Task.ToString();
                                }
                            }

                            taskNames[taskName] = eventInfo->EventDescriptor.Task;

                            // Compute opcode name.  A valid manifest prefers the manifest's name, as for the task.  An opcode
                            // can be defined inside a task, so look it up with the task.
                            string opcodeName = "";
                            string opcodeMessage = null;
                            bool hasOpcodeName = false;
                            // In a valid manifest, whether the opcode is declared for the whole provider rather than inside
                            // the event's task.
                            bool providerLevelOpcode = false;
                            if (eventInfo->EventDescriptor.Opcode != 0)
                            {
                                // winmeta.xml defines opcodes 0-9 and 240-255, so only the provider's own opcodes (10-239)
                                // have names of their own.
                                bool providerOpcode = WinmetaNames.GetOpcodeName(eventInfo->EventDescriptor.Opcode) == null;
                                string opcodeFieldName = null;
                                if (validManifest && providerOpcode)
                                {
                                    opcodeFieldName = GetProviderFieldName(providerGuid, fieldNames, TraceEventNativeMethods.EVENT_FIELD_TYPE.EventOpcodeInformation,
                                        ((ulong)eventInfo->EventDescriptor.Opcode << 16) | eventInfo->EventDescriptor.Task, out opcodeMessage);

                                    // For an event with a task, TDH also finds a provider-level opcode through the task, so it
                                    // is provider-level if the lookup without the task finds the same name.
                                    if (eventInfo->EventDescriptor.Task != 0 && opcodeFieldName != null)
                                    {
                                        string providerLevelMessage;
                                        providerLevelOpcode = GetProviderFieldName(providerGuid, fieldNames, TraceEventNativeMethods.EVENT_FIELD_TYPE.EventOpcodeInformation,
                                            (ulong)eventInfo->EventDescriptor.Opcode << 16, out providerLevelMessage) == opcodeFieldName;
                                    }
                                }

                                // An event without a task uses provider-level opcodes.
                                if (validManifest && eventInfo->EventDescriptor.Task == 0)
                                {
                                    providerLevelOpcode = true;
                                }

                                string opcodeText = ReadEventInfoString(eventInfoBuff, eventInfo->OpcodeNameOffset, eventInfoLength);
                                if (validManifest && opcodeMessage == null && opcodeText != null && opcodeText.Trim().Length != 0)
                                {
                                    opcodeMessage = opcodeText.Trim();
                                }

                                // In a valid manifest, a name with no characters a name can have is no name.
                                if (opcodeFieldName != null)
                                {
                                    opcodeName = MakeLegalName(opcodeFieldName);
                                    hasOpcodeName = opcodeName.Length != 0;
                                }
                                else if (opcodeText != null && !(validManifest && providerOpcode))
                                {
                                    // In a valid manifest, a provider opcode's display text is its message, not its name.
                                    opcodeName = validManifest ? MakeLegalName(opcodeText) : MakeLegalIdentifier(opcodeText);
                                    hasOpcodeName = !validManifest || opcodeName.Length != 0;
                                }

                                if (!hasOpcodeName)
                                {
                                    opcodeName = "opcode_" + eventInfo->EventDescriptor.Opcode.ToString();
                                }
                            }

                            // In a valid manifest, an opcode winmeta.xml defines (0-9 and 240-255) is referred to by winmeta.xml's
                            // name and not declared, so it is not one of the provider's opcode names.
                            string winmetaOpcodeName = validManifest ? WinmetaNames.GetOpcodeName(eventInfo->EventDescriptor.Opcode) : null;

                            // Ensure opcode name is unique.  
                            int opcodeNumForName;
                            if (winmetaOpcodeName == null && opcodeNames.TryGetValue(opcodeName, out opcodeNumForName) && opcodeNumForName != eventInfo->EventDescriptor.Opcode)
                            {
                                // If we did not find a name, use 'opcode and the disambiguator
                                if (!hasOpcodeName)
                                {
                                    opcodeName = "opcode";
                                }

                                // A provider-level opcode is declared once for all tasks, so its name is made with task 0.
                                int taskForName = providerLevelOpcode ? 0 : eventInfo->EventDescriptor.Task;
                                opcodeName = opcodeName + "_" + taskForName.ToString() + "_" + eventInfo->EventDescriptor.Opcode.ToString();

                                // In a valid manifest, that name too must be one no other opcode has.
                                while (validManifest && opcodeNames.TryGetValue(opcodeName, out opcodeNumForName) && opcodeNumForName != eventInfo->EventDescriptor.Opcode)
                                {
                                    opcodeName = opcodeName + "_" + eventInfo->EventDescriptor.Opcode.ToString();
                                }
                            }
                            if (winmetaOpcodeName == null)
                            {
                                opcodeNames[opcodeName] = eventInfo->EventDescriptor.Opcode;
                            }

                            // And event name 
                            string eventName;
                            bool versionInName = eventInfo->EventDescriptor.Version > 0;
                            // An Event Log-era event is identified by its 32-bit message id, which the manifest compiler
                            // packs into the descriptor: bits 0-15 are the Id, bits 16-23 the Version and bits 24-31 the
                            // Opcode.  A valid manifest writes it as the event's value (see below).
                            bool classicEvent = (eventInfo->EventDescriptor.Keyword & WINEVENT_KEYWORD_EVENTLOG_CLASSIC) != 0;
                            uint messageId = ((uint)eventInfo->EventDescriptor.Opcode << 24) | ((uint)eventInfo->EventDescriptor.Version << 16) | eventInfo->EventDescriptor.Id;
                            bool messageIdValue = validManifest && classicEvent;
                            // The Version of an event written with its message id is part of the id (the facility's low
                            // byte), not a version.
                            if (messageIdValue)
                            {
                                versionInName = false;
                            }
                            if (!validManifest || hasTaskName)
                            {
                                eventName = taskName;
                                if (!taskName.EndsWith(opcodeName, StringComparison.OrdinalIgnoreCase))
                                {
                                    eventName += Capitalize(opcodeName);
                                }

                                // The event name becomes the event's symbol and template id, which in a valid manifest must
                                // be C identifiers.
                                if (validManifest)
                                {
                                    eventName = MakeLegalSymbol(eventName);
                                }

                                // Ensure uniqueness of the event name
                                int eventNumForName;
                                // (A valid manifest does this below, for every name.)
                                if (!validManifest && eventNames.TryGetValue(eventName, out eventNumForName) && eventNumForName != eventInfo->EventDescriptor.Id)
                                {
                                    eventName = eventName + eventInfo->EventDescriptor.Id.ToString();
                                }
                            }
                            else if (classicEvent)
                            {
                                // An Event Log-era event without a task name is named by its message id.
                                eventName = "Message_0x" + messageId.ToString("X8");
                            }
                            else
                            {
                                // Without a task name, the event id says more than task_<n> - and is unique.
                                eventName = "Event_" + eventInfo->EventDescriptor.Id.ToString();
                                if (eventInfo->EventDescriptor.Opcode != 0)
                                {
                                    eventName += "_" + (hasOpcodeName ? opcodeName : "Opcode" + eventInfo->EventDescriptor.Opcode.ToString());
                                }
                                eventName = MakeLegalSymbol(eventName);
                            }

                            // In a valid manifest, event names and symbols are unique.  A name or symbol another event has (e.g.
                            // a task named Event_2 and an event with id 2 and no task, or Foo_V1 with version 0 and Foo with
                            // version 1) gets the event id.  A symbol an event with the same id has (an Event Log-era event in
                            // the same task) gets the message id.  The version stays last (e.g. Foo6_V1).
                            string versionSuffix = versionInName ? "_V" + eventInfo->EventDescriptor.Version : "";
                            int otherEventId;
                            while (validManifest &&
                                ((eventNames.TryGetValue(eventName, out otherEventId) && otherEventId != eventInfo->EventDescriptor.Id) ||
                                 symbolNames.TryGetValue(eventName + versionSuffix, out otherEventId)))
                            {
                                eventName = otherEventId != eventInfo->EventDescriptor.Id
                                    ? AppendEventId(eventName, eventInfo->EventDescriptor.Id)
                                    : eventName + "_0x" + messageId.ToString("X8");
                            }

                            eventNames[eventName] = eventInfo->EventDescriptor.Id;
                            string symbolName = eventName + versionSuffix;
                            if (validManifest)
                            {
                                symbolNames[symbolName] = eventInfo->EventDescriptor.Id;
                            }

                            // Get task information
                            TaskInfo taskInfo;
                            if (!tasks.TryGetValue(eventInfo->EventDescriptor.Task, out taskInfo))
                            {
                                tasks[eventInfo->EventDescriptor.Task] = taskInfo = new TaskInfo() { Name = taskName, Message = taskMessage };
                            }

                            // Compute opcode attribute and register non-reserved opcodes with task
                            string opcodeId = null;
                            // An event written with its message id has its opcode in the id.
                            if (eventInfo->EventDescriptor.Opcode != 0 && !messageIdValue)
                            {
                                if (winmetaOpcodeName != null)
                                {
                                    opcodeId = winmetaOpcodeName;
                                }
                                else if (eventInfo->EventDescriptor.Opcode < 10)       // It is a reserved opcode.  
                                {
                                    // For some reason opcodeName does not have the underscore, which we need. 
                                    if (eventInfo->EventDescriptor.Opcode == (byte)TraceEventOpcode.DataCollectionStart)
                                    {
                                        opcodeId = "win:DC_Start";
                                    }
                                    else if (eventInfo->EventDescriptor.Opcode == (byte)TraceEventOpcode.DataCollectionStop)
                                    {
                                        opcodeId = "win:DC_Stop";
                                    }
                                    else
                                    {
                                        opcodeId = "win:" + opcodeName;
                                    }
                                }
                                else
                                {
                                    opcodeId = opcodeName;
                                    SortedDictionary<int, OpcodeInfo> opcodes = providerLevelOpcode ? providerOpcodes : taskInfo.Opcodes;
                                    if (opcodes == null)
                                    {
                                        opcodes = taskInfo.Opcodes = new SortedDictionary<int, OpcodeInfo>();
                                    }

                                    OpcodeInfo declaredOpcode;
                                    if (!opcodes.TryGetValue(eventInfo->EventDescriptor.Opcode, out declaredOpcode))
                                    {
                                        opcodes[eventInfo->EventDescriptor.Opcode] = new OpcodeInfo() { Name = opcodeId, Message = opcodeMessage };
                                    }
                                    else if (validManifest)
                                    {
                                        // The opcode is declared once, so every event that uses it refers to it by that
                                        // declaration's name.
                                        opcodeId = declaredOpcode.Name;
                                    }
                                }
                            }
                            
                            // TODO handle cases outside standard levels 
                            string level = null;
                            if (validManifest)
                            {
                                level = GetLevelName(providerLevels, levelNameSet, eventInfo->EventDescriptor.Level);
                            }
                            else if ((int)TraceEventLevel.Always <= eventInfo->EventDescriptor.Level && eventInfo->EventDescriptor.Level <= (int)TraceEventLevel.Verbose)
                            {
                                var asLevel = (TraceEventLevel)eventInfo->EventDescriptor.Level;
                                level = "win:" + asLevel;
                            }

                            var keywordStr = GetKeywordStr(keywords, (ulong)eventInfo->EventDescriptor.Keyword, keywordNameSet);
                            if (messageIdValue)
                            {
                                // The manifest compiler takes a 32-bit event value as a message id only with this keyword.
                                keywordStr = keywordStr.Length != 0 ? keywordStr + " win:EventlogClassic" : "win:EventlogClassic";
                            }

                            // Process properties and build template content using XmlWriter
                            string templateName = null;
                            if (eventInfo->TopLevelPropertyCount != 0)
                            {
                                string[] propertyNames = new string[eventInfo->TopLevelPropertyCount];
                                var templateSb = new StringBuilder();
                                using (var tw = XmlWriter.Create(templateSb, fragmentSettings))
                                {
                                    for (int j = 0; j < eventInfo->TopLevelPropertyCount; j++)
                                    {
                                        EVENT_PROPERTY_INFO* propertyInfo = &propertyInfos[j];
                                        var propertyName = new string((char*)(&eventInfoBuff[propertyInfo->NameOffset]));
                                        propertyNames[j] = propertyName;
                                        string mapAttrib = null;

                                        // Deal with any maps (bit fields or enumerations)
                                        if (propertyInfo->MapNameOffset != 0)
                                        {
                                            string mapName = new string((char*)(&eventInfoBuff[propertyInfo->MapNameOffset]));

                                            if (enumBuffer == null)
                                            {
                                                enumBuffer = (byte*)System.Runtime.InteropServices.Marshal.AllocHGlobal(buffSize);
                                            }

                                            string existingDisplayName;
                                            if (!enumIntern.ContainsKey(mapName))
                                            {
                                                EVENT_MAP_INFO* enumInfo = (EVENT_MAP_INFO*)enumBuffer;
                                                // TDH sets the size to the bytes it used, so pass enumBuffer's full size each time.
                                                int enumBufferSize = buffSize;
                                                var hr = TdhGetEventMapInformation(&eventRecord, mapName, enumInfo, ref enumBufferSize);
                                                if (hr == 0)
                                                {
                                                    // We only support manifest enums for now.  
                                                    if (enumInfo->Flag == MAP_FLAGS.EVENTMAP_INFO_FLAG_MANIFEST_VALUEMAP ||
                                                        enumInfo->Flag == MAP_FLAGS.EVENTMAP_INFO_FLAG_MANIFEST_BITMAP)
                                                    {
                                                        string enumName = new string((char*)(&enumBuffer[enumInfo->NameOffset]));

                                                        // Render map XML using XmlWriter
                                                        var mapSb = new StringBuilder();
                                                        using (var mw = XmlWriter.Create(mapSb, fragmentSettings))
                                                        {
                                                            mw.WriteStartElement(
                                                                enumInfo->Flag == MAP_FLAGS.EVENTMAP_INFO_FLAG_MANIFEST_VALUEMAP
                                                                    ? "valueMap" : "bitMap");
                                                            mw.WriteAttributeString("name", enumName);

                                                            EVENT_MAP_ENTRY* mapEntries = &enumInfo->MapEntryArray;
                                                            for (int k = 0; k < enumInfo->EntryCount; k++)
                                                            {
                                                                int value = mapEntries[k].Value;
                                                                string valueName = new string((char*)(&enumBuffer[mapEntries[k].NameOffset])).Trim();
                                                                string stringId = $"map_{enumName}{valueName}";

                                                                mw.WriteStartElement("map");
                                                                mw.WriteAttributeString("value", $"0x{value:x}");
                                                                mw.WriteAttributeString("message", $"$(string.{stringId})");
                                                                mw.WriteEndElement();

                                                                if (emittedStringIds.Add(stringId))
                                                                {
                                                                    enumLocalizations.Add(new KeyValuePair<string, string>(stringId, valueName));
                                                                }
                                                            }

                                                            mw.WriteEndElement(); // valueMap or bitMap
                                                        }

                                                        enumIntern[mapName] = mapSb.ToString();
                                                        enumDisplayNames[mapName] = enumName;
                                                    }
                                                }
                                            }

                                            if (enumDisplayNames.TryGetValue(mapName, out existingDisplayName))
                                            {
                                                mapAttrib = existingDisplayName;
                                            }
                                        }

                                        // Remove anything that does not look like an ID (.e.g space)
                                        propertyName = Regex.Replace(propertyName, "[^A-Za-z0-9_]", "");
                                        TdhInputType propertyType = propertyInfo->InType;
                                        string countAttrib = null;
                                        string lengthAttrib = null;

                                        if ((propertyInfo->Flags & PROPERTY_FLAGS.ParamCount) != 0)
                                        {
                                            countAttrib = propertyNames[propertyInfo->CountOrCountIndex];
                                        }
                                        else if ((propertyInfo->Flags & PROPERTY_FLAGS.ParamLength) != 0)
                                        {
                                            lengthAttrib = propertyNames[propertyInfo->LengthOrLengthIndex];
                                        }

                                        // A struct's OutType slot holds NumOfStructMembers, not an output type.
                                        string outTypeAttrib = (propertyInfo->Flags & PROPERTY_FLAGS.Struct) == 0 ?
                                            GetManifestOutTypeName(propertyType, propertyInfo->OutType) : null;

                                        tw.WriteStartElement("data");
                                        tw.WriteAttributeString("name", propertyName);
                                        tw.WriteAttributeString("inType", "win:" + propertyType.ToString());
                                        if (outTypeAttrib != null)
                                        {
                                            tw.WriteAttributeString("outType", outTypeAttrib);
                                        }
                                        if (mapAttrib != null)
                                        {
                                            tw.WriteAttributeString("map", mapAttrib);
                                        }
                                        if (countAttrib != null)
                                        {
                                            tw.WriteAttributeString("count", countAttrib);
                                        }
                                        if (lengthAttrib != null)
                                        {
                                            tw.WriteAttributeString("length", lengthAttrib);
                                        }
                                        tw.WriteEndElement();
                                    }
                                }

                                // Template dedup using rendered content
                                string templateContent = templateSb.ToString();
                                if (!templateIntern.TryGetValue(templateContent, out templateName))
                                {
                                    templateName = eventName + "Args";
                                    if (versionInName)
                                    {
                                        templateName += "_V" + eventInfo->EventDescriptor.Version;
                                    }

                                    // In a valid manifest, a different layout never reuses a template id.
                                    while (validManifest && templateIntern.ContainsValue(templateName))
                                    {
                                        templateName = templateName + "_" + eventInfo->EventDescriptor.Id.ToString();
                                    }

                                    templateIntern[templateContent] = templateName;
                                }
                            }

                            // Render event element using XmlWriter
                            var eventSb = new StringBuilder();
                            using (var ew = XmlWriter.Create(eventSb, fragmentSettings))
                            {
                                ew.WriteStartElement("event");
                                // An event written with its message id has its Id, Version and Opcode in the id, which keeps
                                // apart events that differ only in those bytes (e.g. Kerberos's 0x0000000D and 0x8000000D), and
                                // so has no version of its own.
                                ew.WriteAttributeString("value", messageIdValue ? "0x" + messageId.ToString("X8") : eventInfo->EventDescriptor.Id.ToString());
                                ew.WriteAttributeString("symbol", symbolName);
                                if (!messageIdValue)
                                {
                                    ew.WriteAttributeString("version", eventInfo->EventDescriptor.Version.ToString());
                                }
                                // Task 0 means the event has no task, and a valid manifest cannot declare task 0.
                                if (!validManifest || eventInfo->EventDescriptor.Task != 0)
                                {
                                    ew.WriteAttributeString("task", taskName);
                                }
                                
                                if (opcodeId != null)
                                {
                                    ew.WriteAttributeString("opcode", opcodeId);
                                }
                                
                                if (level != null)
                                {
                                    ew.WriteAttributeString("level", level);
                                }
                                
                                if (keywordStr.Length > 0)
                                {
                                    ew.WriteAttributeString("keywords", keywordStr);
                                }
                                
                                if (templateName != null)
                                {
                                    ew.WriteAttributeString("template", templateName);
                                }
                                
                                ew.WriteEndElement();
                            }

                            List<string> eventList;
                            if (!events.TryGetValue(eventInfo->EventDescriptor.Id, out eventList))
                            {
                                events[eventInfo->EventDescriptor.Id] = eventList = new List<string>();
                            }
                            eventList.Add(eventSb.ToString());
                        }
                    }
                }
            }
            finally
            {
                if (enumBuffer != null)
                {
                    System.Runtime.InteropServices.Marshal.FreeHGlobal((IntPtr)enumBuffer);
                }
                if (versionBuffer != null)
                {
                    Marshal.FreeHGlobal((IntPtr)versionBuffer);
                }
            }

            if (providerName == null)
            {
                throw new ApplicationException("Could not find provider with at GUID of " + providerGuid.ToString());
            }

            // Now write the XML using XmlWriter
            var sb = new StringBuilder();
            var settings = new XmlWriterSettings
            {
                Indent = true,
                IndentChars = " ",
                NewLineChars = "\r\n",
                OmitXmlDeclaration = true
            };

            using (var writer = XmlWriter.Create(sb, settings))
            {
                writer.WriteStartElement("instrumentationManifest", "http://schemas.microsoft.com/win/2004/08/events");
                
                writer.WriteStartElement("instrumentation");
                writer.WriteAttributeString("xmlns", "xs", null, "http://www.w3.org/2001/XMLSchema");
                writer.WriteAttributeString("xmlns", "xsi", null, "http://www.w3.org/2001/XMLSchema-instance");
                writer.WriteAttributeString("xmlns", "win", null, "http://manifests.microsoft.com/win/2004/08/windows/events");

                // A provider's keyword, task, opcode and level names can have a namespace prefix (e.g. ut:TcpipEndpoint).
                // Its own manifest declared the prefix, but TDH keeps only the name, so a valid manifest declares each
                // prefix again with a placeholder namespace.
                if (validManifest)
                {
                    foreach (var prefix in GetNamePrefixes(keywords.Values, tasks, providerOpcodes, providerLevels))
                    {
                        writer.WriteAttributeString("xmlns", prefix, null, "urn:unknown-namespace:" + prefix);
                    }
                }
                
                writer.WriteStartElement("events");
                
                writer.WriteStartElement("provider");
                writer.WriteAttributeString("name", providerName);
                writer.WriteAttributeString("guid", "{" + providerGuid.ToString() + "}");
                writer.WriteAttributeString("resourceFileName", providerName);
                writer.WriteAttributeString("messageFileName", providerName);
                // The provider symbol, like an event symbol, must be a C identifier in a valid manifest.
                string providerSymbol = Regex.Replace(providerName, @"[^\w]", "");
                writer.WriteAttributeString("symbol", validManifest ? MakeLegalSymbol(providerSymbol) : providerSymbol);
                writer.WriteAttributeString("source", "Xml");

                // Collect localized strings
                List<KeyValuePair<string, string>> localizedStrings = new List<KeyValuePair<string, string>>();

                // Levels.  Only a valid manifest has any (winmeta.xml's are not declared).
                if (providerLevels.Count > 0)
                {
                    writer.WriteStartElement("levels");
                    foreach (var levelValue in providerLevels)
                    {
                        string stringId = $"level_{levelValue.Value.Key}";
                        writer.WriteStartElement("level");
                        writer.WriteAttributeString("name", levelValue.Value.Key);
                        writer.WriteAttributeString("value", levelValue.Key.ToString());
                        writer.WriteAttributeString("message", $"$(string.{stringId})");
                        writer.WriteEndElement();

                        if (emittedStringIds.Add(stringId))
                        {
                            localizedStrings.Add(new KeyValuePair<string, string>(stringId, levelValue.Value.Value));
                        }
                    }
                    writer.WriteEndElement(); // levels
                }

                // Keywords
                if (keywords.Count > 0)
                {
                    writer.WriteStartElement("keywords");
                    foreach (var keyValue in keywords)
                    {
                        string stringId = $"keyword_{keyValue.Value}";
                        writer.WriteStartElement("keyword");
                        writer.WriteAttributeString("name", keyValue.Value);
                        writer.WriteAttributeString("message", $"$(string.{stringId})");
                        writer.WriteAttributeString("mask", $"0x{keyValue.Key:x}");
                        writer.WriteEndElement();
                        
                        if (emittedStringIds.Add(stringId))
                        {
                            string keywordMessage;
                            if (!keywordMessages.TryGetValue(keyValue.Key, out keywordMessage))
                            {
                                keywordMessage = keyValue.Value;
                            }
                            localizedStrings.Add(new KeyValuePair<string, string>(stringId, keywordMessage));
                        }
                    }
                    writer.WriteEndElement(); // keywords
                }

                // Tasks.  In a valid manifest, events with task 0 (no task) have no task attribute, so task 0 is not
                // declared and its opcodes are declared for the whole provider.
                bool hasTasks = false;
                foreach (var taskValue in tasks.Keys)
                {
                    if (validManifest && taskValue == 0)
                    {
                        continue;
                    }

                    if (!hasTasks)
                    {
                        writer.WriteStartElement("tasks");
                        hasTasks = true;
                    }

                    var task = tasks[taskValue];
                    string taskStringId = $"task_{task.Name}";
                    
                    writer.WriteStartElement("task");
                    writer.WriteAttributeString("name", task.Name);
                    writer.WriteAttributeString("message", $"$(string.{taskStringId})");
                    writer.WriteAttributeString("value", taskValue.ToString());
                    
                    if (emittedStringIds.Add(taskStringId))
                    {
                        localizedStrings.Add(new KeyValuePair<string, string>(taskStringId, task.Message ?? task.Name));
                    }
                    
                    WriteOpcodes(writer, task.Opcodes, taskValue, task.Name, validManifest, emittedStringIds, localizedStrings);

                    writer.WriteEndElement(); // task
                }
                if (hasTasks)
                {
                    writer.WriteEndElement(); // tasks
                }

                if (providerOpcodes.Count != 0)
                {
                    WriteOpcodes(writer, providerOpcodes, 0, null, validManifest, emittedStringIds, localizedStrings);
                }

                // Maps
                if (enumIntern.Count > 0)
                {
                    writer.WriteStartElement("maps");
                    foreach (var mapXml in enumIntern.Values)
                    {
                        writer.WriteRaw(mapXml);
                    }
                    writer.WriteEndElement(); // maps
                    
                    localizedStrings.AddRange(enumLocalizations);
                }

                // Events
                writer.WriteStartElement("events");
                foreach (var eventList in events.Values)
                {
                    foreach (var eventXml in eventList)
                    {
                        writer.WriteRaw(eventXml);
                    }
                }
                writer.WriteEndElement(); // events

                // Templates
                writer.WriteStartElement("templates");
                foreach (var kvp in templateIntern)
                {
                    writer.WriteStartElement("template");
                    writer.WriteAttributeString("tid", kvp.Value);
                    writer.WriteRaw(kvp.Key);
                    writer.WriteEndElement(); // template
                }
                writer.WriteEndElement(); // templates
                
                writer.WriteEndElement(); // provider
                writer.WriteEndElement(); // events
                writer.WriteEndElement(); // instrumentation

                // Localization
                if (localizedStrings.Count > 0)
                {
                    writer.WriteStartElement("localization");
                    writer.WriteStartElement("resources");
                    writer.WriteAttributeString("culture", IetfLanguageTag(CultureInfo.CurrentUICulture));
                    
                    writer.WriteStartElement("stringTable");
                    foreach (var entry in localizedStrings)
                    {
                        writer.WriteStartElement("string");
                        writer.WriteAttributeString("id", entry.Key);
                        writer.WriteAttributeString("value", entry.Value);
                        writer.WriteEndElement();
                    }
                    writer.WriteEndElement(); // stringTable
                    
                    writer.WriteEndElement(); // resources
                    writer.WriteEndElement(); // localization
                }
                
                writer.WriteEndElement(); // instrumentationManifest
            }

            return sb.ToString();
        }

        #region private
        // Borrowed from Core CLR System.Globalization.CultureInfo
        private static string IetfLanguageTag(CultureInfo culture)
        {
            // special case the compatibility cultures
            switch (culture.Name)
            {
                case "zh-CHT":
                    return "zh-Hant";
                case "zh-CHS":
                    return "zh-Hans";
                default:
                    return culture.Name;
            }
        }

        /// <summary>
        /// Reads every event of 'version' with TdhGetAllEventsInformation into 'buffer', which the caller owns and
        /// frees, allocating or growing it as needed. 'eventInfos' is refilled with each event's TRACE_EVENT_INFO,
        /// keyed by descriptor; the infos point into 'buffer' and are valid until the next call. Returns the bytes of
        /// 'buffer' that TDH filled. If the call fails, or tdh.dll on this OS does not export it, 'eventInfos' is left
        /// empty, 0 is returned, and the caller falls back to TdhGetManifestEventInformation, as it also does for an
        /// event whose TRACE_EVENT_INFO does not fit in the filled bytes.
        /// </summary>
        private static int GetAllEventsInformation(Guid providerGuid, byte version, ref byte* buffer, ref int bufferSize, Dictionary<EVENT_DESCRIPTOR, IntPtr> eventInfos)
        {
            eventInfos.Clear();

            // Only the provider and version are used to select the events.
            TraceEventNativeMethods.EVENT_RECORD eventRecord = new TraceEventNativeMethods.EVENT_RECORD();
            eventRecord.EventHeader.ProviderId = providerGuid;
            eventRecord.EventHeader.Version = version;

            int count, status, size;
            try
            {
                for (; ; )
                {
                    if (buffer == null)
                    {
                        buffer = (byte*)Marshal.AllocHGlobal(bufferSize);
                    }

                    size = bufferSize;
                    // pIndex is the position of the event whose Id matches the record's, not an offset to the first.
                    status = TdhGetAllEventsInformation(&eventRecord, IntPtr.Zero, out _, out count, buffer, ref size);
                    if (status != 122 || 2_000_000 < size) // 122 == Insufficient buffer keep it under 2Meg
                    {
                        break;
                    }

                    Marshal.FreeHGlobal((IntPtr)buffer);
                    buffer = null;
                    bufferSize = size;
                }
            }
            catch (EntryPointNotFoundException)
            {
                // tdh.dll on this OS does not export TdhGetAllEventsInformation.
                return 0;
            }

            // On success TDH sets 'size' to the bytes it filled, which bounds every read of the buffer.
            size = Math.Min(size, bufferSize);
            if (status != 0 || count < 0 || (long)count * sizeof(TRACE_EVENT_INFO*) > size)
            {
                return 0;
            }

            // The buffer starts with 'count' TRACE_EVENT_INFO pointers into itself.
            var versionEventInfos = (TRACE_EVENT_INFO**)buffer;
            for (int i = 0; i < count; i++)
            {
                long offset = (byte*)versionEventInfos[i] - buffer;
                if (0 <= offset && offset <= size && TdhEventParser.ValidateEventInfo(versionEventInfos[i], size - (int)offset))
                {
                    eventInfos[versionEventInfos[i]->EventDescriptor] = (IntPtr)versionEventInfos[i];
                }
            }

            return size;
        }

        /// <summary>
        /// Returns the string at 'offset' in an event's TRACE_EVENT_INFO, of which TDH returned 'length' bytes, or null
        /// if 'offset' is 0 or the string is not within those bytes.
        /// </summary>
        private static unsafe string ReadEventInfoString(byte* eventInfo, int offset, int length)
        {
            string value;
            return TdhEventParser.TryReadUnicodeString(eventInfo, offset, length, out value) ? value : null;
        }

        /// <summary>
        /// Returns the name the provider's manifest gives a task or opcode, or null if TDH has none, and its message in
        /// 'message' (null if none).  'value' is the task, or (opcode &lt;&lt; 16) | task for an opcode.  Results are
        /// cached in 'fieldNames'.
        /// </summary>
        private static unsafe string GetProviderFieldName(Guid providerGuid, Dictionary<ulong, KeyValuePair<string, string>> fieldNames,
            TraceEventNativeMethods.EVENT_FIELD_TYPE fieldType, ulong value, out string message)
        {
            KeyValuePair<string, string> field;
            if (!fieldNames.TryGetValue(value, out field))
            {
                string name = null;
                message = null;
                int size = 0;
                if (TraceEventNativeMethods.TdhQueryProviderFieldInformation(ref providerGuid, value, fieldType, null, ref size) == 122)  // ERROR_INSUFFICIENT_BUFFER
                {
                    var buffer = new byte[size];
                    fixed (byte* bufferPtr = buffer)
                    {
                        var fieldsDesc = (TraceEventNativeMethods.PROVIDER_FIELD_INFOARRAY*)bufferPtr;
                        var fieldInfo = (TraceEventNativeMethods.PROVIDER_FIELD_INFO*)&fieldsDesc[1];
                        if (TraceEventNativeMethods.TdhQueryProviderFieldInformation(ref providerGuid, value, fieldType, fieldsDesc, ref size) == 0)
                        {
                            // Only the first entry is read, so it and the header before it must be in the bytes TDH
                            // returned (at most the buffer's size).  A string that is not within them is treated as absent.
                            size = Math.Min(size, buffer.Length);
                            if (TdhEventParser.ValidateRange(size, 0, sizeof(TraceEventNativeMethods.PROVIDER_FIELD_INFOARRAY) + sizeof(TraceEventNativeMethods.PROVIDER_FIELD_INFO)) &&
                                fieldsDesc->NumberOfElements > 0 &&
                                TdhEventParser.TryReadUnicodeString(bufferPtr, fieldInfo->NameOffset, size, out name) && name != null)
                            {
                                // TDH appends a space to the message.
                                if (TdhEventParser.TryReadUnicodeString(bufferPtr, fieldInfo->DescriptionOffset, size, out message) && message != null)
                                {
                                    message = message.Trim();
                                }
                            }
                        }
                    }
                }

                field = new KeyValuePair<string, string>(string.IsNullOrEmpty(name) ? null : name, string.IsNullOrEmpty(message) ? null : message);
                fieldNames[value] = field;
            }

            message = field.Value;
            return field.Key;
        }

        /// <summary>
        /// Returns 'name' as a C identifier, which event symbols and template ids must be: any other character becomes
        /// '_', and a leading digit gets a '_' in front.
        /// </summary>
        private static string MakeLegalSymbol(string name)
        {
            var symbol = new StringBuilder(name.Length + 1);
            if (name.Length == 0 || ('0' <= name[0] && name[0] <= '9'))
            {
                symbol.Append('_');
            }
            foreach (char c in name)
            {
                bool legal = ('a' <= c && c <= 'z') || ('A' <= c && c <= 'Z') || ('0' <= c && c <= '9') || c == '_';
                symbol.Append(legal ? c : '_');
            }
            return symbol.ToString();
        }

        /// <summary>
        /// Returns the namespace prefixes used by the provider's keyword, task, opcode and level names, other than the ones
        /// the manifest always declares.
        /// </summary>
        private static SortedSet<string> GetNamePrefixes(IEnumerable<string> keywordNames, SortedDictionary<int, TaskInfo> tasks,
            SortedDictionary<int, OpcodeInfo> providerOpcodes, SortedDictionary<int, KeyValuePair<string, string>> providerLevels)
        {
            var prefixes = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var keyword in keywordNames)
            {
                AddNamePrefix(prefixes, keyword);
            }
            foreach (var task in tasks.Values)
            {
                AddNamePrefix(prefixes, task.Name);
                if (task.Opcodes != null)
                {
                    foreach (var opcode in task.Opcodes.Values)
                    {
                        AddNamePrefix(prefixes, opcode.Name);
                    }
                }
            }
            foreach (var opcode in providerOpcodes.Values)
            {
                AddNamePrefix(prefixes, opcode.Name);
            }
            foreach (var level in providerLevels.Values)
            {
                AddNamePrefix(prefixes, level.Key);
            }

            prefixes.Remove("win");
            prefixes.Remove("xs");
            prefixes.Remove("xsi");
            return prefixes;
        }

        private static void AddNamePrefix(SortedSet<string> prefixes, string name)
        {
            string prefix;
            if (TryGetNamePrefix(name, out prefix))
            {
                prefixes.Add(prefix);
            }
        }

        /// <summary>
        /// Returns true if 'name' is a namespace-prefixed name (prefix:local, both valid XML names), with its prefix.
        /// Prefixes starting with "xml" are reserved, so they do not count.
        /// </summary>
        private static bool TryGetNamePrefix(string name, out string prefix)
        {
            prefix = null;
            int colon = name.IndexOf(':');
            if (colon <= 0 || colon != name.LastIndexOf(':') || !IsNCName(name, 0, colon) || !IsNCName(name, colon + 1, name.Length))
            {
                return false;
            }

            prefix = name.Substring(0, colon);
            return !prefix.StartsWith("xml", StringComparison.OrdinalIgnoreCase);
        }

        // Returns true if name[start, end) is a valid XML name without a colon.
        private static bool IsNCName(string name, int start, int end)
        {
            if (start >= end || !XmlConvert.IsStartNCNameChar(name[start]))
            {
                return false;
            }
            for (int i = start + 1; i < end; i++)
            {
                if (!XmlConvert.IsNCNameChar(name[i]))
                {
                    return false;
                }
            }
            return true;
        }

        /// <summary>
        /// Writes an opcodes element with 'opcodes', if there are any: those of task 'taskValue' named 'taskName', or those
        /// declared for the whole provider when 'taskValue' is 0.
        /// </summary>
        private static void WriteOpcodes(XmlWriter writer, SortedDictionary<int, OpcodeInfo> opcodes, int taskValue, string taskName, bool validManifest,
            HashSet<string> emittedStringIds, List<KeyValuePair<string, string>> localizedStrings)
        {
            if (opcodes == null)
            {
                return;
            }

            writer.WriteStartElement("opcodes");
            foreach (var keyValue in opcodes)
            {
                // In a valid manifest the string id is built from the numbers, so different opcodes never share one
                // (task AB with opcode C, and task A with opcode BC, would otherwise both be opcode_ABC).
                string opcodeStringId = validManifest ? $"opcode_{taskValue}_{keyValue.Key}" : $"opcode_{taskName}{keyValue.Value.Name}";
                writer.WriteStartElement("opcode");
                writer.WriteAttributeString("name", keyValue.Value.Name);
                writer.WriteAttributeString("message", $"$(string.{opcodeStringId})");
                writer.WriteAttributeString("value", keyValue.Key.ToString());
                writer.WriteEndElement();

                if (emittedStringIds.Add(opcodeStringId))
                {
                    localizedStrings.Add(new KeyValuePair<string, string>(opcodeStringId, keyValue.Value.Message ?? keyValue.Value.Name));
                }
            }
            writer.WriteEndElement(); // opcodes
        }

        private static string MakeLegalIdentifier(string name)
        {
            // TODO FIX NOW beef this up.
            name = name.Replace(" ", "");
            name = name.Replace("-", "_");
            return name;
        }

        /// <summary>
        /// Returns a keyword, task, opcode or level name usable in a valid manifest.  Spaces are removed.  A namespace
        /// prefix (e.g. "wls:Verbose10") is then kept as written and declared (see GetNamePrefixes), and only the rest of
        /// the name is cleaned (see MakeNCName); otherwise the whole name is cleaned, so any other ':' becomes '_'.
        /// Returns "" if nothing is left.
        /// </summary>
        internal static string MakeLegalName(string name)
        {
            name = name.Replace(" ", "");
            int colon = name.IndexOf(':');
            if (colon > 0 && colon == name.LastIndexOf(':') && IsNCName(name, 0, colon))
            {
                string prefixedName = name.Substring(0, colon + 1) + MakeNCName(name.Substring(colon + 1));
                string prefix;
                if (TryGetNamePrefix(prefixedName, out prefix))
                {
                    return prefixedName;
                }
            }

            return MakeNCName(name);
        }

        /// <summary>
        /// Returns 'name' as a valid XML name without a colon: MakeLegalIdentifier's changes, then every other character
        /// an XML name cannot contain (including ':') becomes '_', and '_' is added before a first character a name
        /// cannot start with.  Returns "" if 'name' has no characters left.
        /// </summary>
        private static string MakeNCName(string name)
        {
            name = MakeLegalIdentifier(name);
            if (name.Length == 0)
            {
                return name;
            }

            var sb = new StringBuilder(name.Length + 1);
            if (!XmlConvert.IsStartNCNameChar(name[0]))
            {
                sb.Append('_');
            }
            foreach (char c in name)
            {
                sb.Append(XmlConvert.IsNCNameChar(c) ? c : '_');
            }

            return sb.ToString();
        }

        /// <summary>
        /// Generates a space separated list of set of keywords 'keywordSet' using the table 'keywords'
        /// It will generate new keyword names if needed and add them to 'keywords' if they are not present.  
        /// </summary>
        /// <param name="keywords">The keyword names, keyed by mask.</param>
        /// <param name="keywordSet">The keywords to list.</param>
        /// <param name="keywordNames">If not null (a valid manifest), the names used so far, which a new name must not
        /// repeat; winmeta.xml's keywords 48-54 are then listed too, by winmeta.xml's names.</param>
        private static string GetKeywordStr(SortedDictionary<ulong, string> keywords, ulong keywordSet, HashSet<string> keywordNames)
        {
            var ret = "";
            // TODO FIX NOW  what should we be doing here?   I do want pass along channel information
            // We skip the reserved keywords (48 and above), except that a valid manifest lists winmeta.xml's 48-54.
            int keywordBits = keywordNames != null ? 55 : 48;
            for (int i = 0; i < keywordBits; i++)
            {
                ulong keyword = 1UL << i;
                if ((keyword & keywordSet) != 0)
                {
                    string keywordStr = WinmetaNames.GetKeywordName(keyword);
                    if (keywordStr == null && !keywords.TryGetValue(keyword, out keywordStr))
                    {
                        keywordStr = "keyword_" + keyword.ToString("x");
                        if (keywordNames != null)
                        {
                            keywordStr = MakeUniqueName(keywordStr, keyword.ToString("x"), keywordNames);
                        }
                        keywords[keyword] = keywordStr;
                    }
                    if (ret.Length != 0)
                    {
                        ret += " ";
                    }

                    ret += keywordStr;
                }
            }
            return ret;
        }

        /// <summary>
        /// Returns 'name' followed by the event id, with an underscore between them if 'name' ends in a digit (e.g. Foo6
        /// and Event_2_2).
        /// </summary>
        private static string AppendEventId(string name, int id)
        {
            return name + (name.Length != 0 && char.IsDigit(name[name.Length - 1]) ? "_" : "") + id.ToString();
        }

        /// <summary>
        /// Returns 'name', or if 'names' already has it, 'name' followed by '_' and 'value' (a keyword's mask or a level's
        /// value) until it does not, and adds it to 'names'.
        /// </summary>
        private static string MakeUniqueName(string name, string value, HashSet<string> names)
        {
            while (!names.Add(name))
            {
                name = name + "_" + value;
            }
            return name;
        }

        /// <summary>
        /// Returns the manifest name of 'level': winmeta.xml's name for 0-15, otherwise the provider's own level.  A level
        /// the provider does not declare is added to 'providerLevels' as level_&lt;value&gt;, unique among 'levelNames'.
        /// </summary>
        internal static string GetLevelName(SortedDictionary<int, KeyValuePair<string, string>> providerLevels, HashSet<string> levelNames, byte level)
        {
            string winmetaName = WinmetaNames.GetLevelName(level);
            if (winmetaName != null)
            {
                return winmetaName;
            }

            KeyValuePair<string, string> providerLevel;
            if (!providerLevels.TryGetValue(level, out providerLevel))
            {
                string name = MakeUniqueName("level_" + level.ToString(), level.ToString(), levelNames);
                providerLevels[level] = providerLevel = new KeyValuePair<string, string>(name, name);
            }

            return providerLevel.Key;
        }

        /// <summary>
        /// Returns the manifest name of 'outType' as winmeta.xml spells it, or null if 'outType' is the default output
        /// type of 'inType' and so need not be written.  Manifest type names are case-sensitive, both for mc.exe and for
        /// ProviderManifest, so these are not the TdhOutputType member names.
        /// </summary>
        private static string GetManifestOutTypeName(TdhInputType inType, TdhOutputType outType)
        {
            if (outType == GetDefaultOutType(inType))
            {
                return null;
            }

            switch (outType)
            {
                case TdhOutputType.String: return "xs:string";
                case TdhOutputType.Datetime: return "xs:dateTime";
                case TdhOutputType.Byte: return "xs:byte";
                case TdhOutputType.UnsignedByte: return "xs:unsignedByte";
                case TdhOutputType.Short: return "xs:short";
                case TdhOutputType.UnsignedShort: return "xs:unsignedShort";
                case TdhOutputType.Int: return "xs:int";
                case TdhOutputType.UnsignedInt: return "xs:unsignedInt";
                case TdhOutputType.Long: return "xs:long";
                case TdhOutputType.UnsignedLong: return "xs:unsignedLong";
                case TdhOutputType.Float: return "xs:float";
                case TdhOutputType.Double: return "xs:double";
                case TdhOutputType.Boolean: return "xs:boolean";
                case TdhOutputType.Guid: return "xs:GUID";
                case TdhOutputType.HexBinary: return "xs:hexBinary";
                case TdhOutputType.HexInt8: return "win:HexInt8";
                case TdhOutputType.HexInt16: return "win:HexInt16";
                case TdhOutputType.HexInt32: return "win:HexInt32";
                case TdhOutputType.HexInt64: return "win:HexInt64";
                case TdhOutputType.Pid: return "win:PID";
                case TdhOutputType.Tid: return "win:TID";
                case TdhOutputType.Port: return "win:Port";
                case TdhOutputType.Ipv4: return "win:IPv4";
                case TdhOutputType.Ipv6: return "win:IPv6";
                case TdhOutputType.SocketAddress: return "win:SocketAddress";
                case TdhOutputType.CimDateTime: return "win:CIMDateTime";
                case TdhOutputType.EtwTime: return "win:ETWTIME";
                case TdhOutputType.Xml: return "win:Xml";
                case TdhOutputType.ErrorCode: return "win:ErrorCode";
                case TdhOutputType.Win32Error: return "win:Win32Error";
                case TdhOutputType.NtStatus: return "win:NTSTATUS";
                case TdhOutputType.HResult: return "win:HResult";
                case TdhOutputType.CultureInsensitiveDateTime: return "win:DateTimeCultureInsensitive";
                case TdhOutputType.JSON: return "win:Json";
                case TdhOutputType.UTF8: return "win:Utf8";
                case TdhOutputType.Pkcs7WithTypeInfo: return "win:Pkcs7WithTypeInfo";
                case TdhOutputType.CodePointer: return "win:CodePointer";
                case TdhOutputType.DateTimeUtc: return "win:DateTimeUtc";
                default: return null;      // Null, or a WBEM output type that has no manifest name.
            }
        }

        /// <summary>
        /// Returns the output type winmeta.xml gives 'inType' when a manifest does not name one, or TdhOutputType.Null
        /// for an input type that has no default.  TDH reports this default for fields whose manifest has no outType.
        /// </summary>
        private static TdhOutputType GetDefaultOutType(TdhInputType inType)
        {
            switch (inType)
            {
                case TdhInputType.UnicodeString:
                case TdhInputType.AnsiString:
                case TdhInputType.SID:
                case TdhInputType.CountedUnicodeString:
                case TdhInputType.CountedAnsiString:
                    return TdhOutputType.String;
                case TdhInputType.Int8: return TdhOutputType.Byte;
                case TdhInputType.UInt8: return TdhOutputType.UnsignedByte;
                case TdhInputType.Int16: return TdhOutputType.Short;
                case TdhInputType.UInt16: return TdhOutputType.UnsignedShort;
                case TdhInputType.Int32: return TdhOutputType.Int;
                case TdhInputType.UInt32: return TdhOutputType.UnsignedInt;
                case TdhInputType.Int64: return TdhOutputType.Long;
                case TdhInputType.UInt64: return TdhOutputType.UnsignedLong;
                case TdhInputType.Float: return TdhOutputType.Float;
                case TdhInputType.Double: return TdhOutputType.Double;
                case TdhInputType.Boolean: return TdhOutputType.Boolean;
                case TdhInputType.Binary:
                case TdhInputType.CountedBinary:
                    return TdhOutputType.HexBinary;
                case TdhInputType.GUID: return TdhOutputType.Guid;
                case TdhInputType.Pointer: return TdhOutputType.HexInt64;
                case TdhInputType.FILETIME:
                case TdhInputType.SYSTEMTIME:
                    return TdhOutputType.Datetime;
                case TdhInputType.HexInt32: return TdhOutputType.HexInt32;
                case TdhInputType.HexInt64: return TdhOutputType.HexInt64;
                default: return TdhOutputType.Null;
            }
        }


        /// <summary>
        /// Class used to accumulate information about Tasks in the implementation of GetManifestForRegisteredProvider
        /// </summary>
        private class TaskInfo
        {
            public string Name;
            public string Message;                          // The task's display text, or null to use its name.
            public SortedDictionary<int, OpcodeInfo> Opcodes;
        }

        /// <summary>
        /// An opcode declared in the manifest generated by GetManifestForRegisteredProvider
        /// </summary>
        private class OpcodeInfo
        {
            public string Name;
            public string Message;                          // The opcode's display text, or null to use its name.
        }

        private static string Capitalize(string str)
        {
            if (str.Length == 0)
            {
                return str;
            }

            char c = str[0];
            if (Char.IsUpper(c))
            {
                return str;
            }

            return (str.Substring(0, 1).ToUpper() + str.Substring(1));
        }

        internal override DynamicTraceEventData TryLookup(TraceEvent unknownEvent)
        {
            return TryLookupWorker(unknownEvent, MapTable);
        }

        /// <summary>
        /// Try to look up 'unknonwEvent using TDH or the TraceLogging mechanism.   if 'mapTable' is non-null it will be used
        /// look up the string names for fields that have bitsets or enumerated values.   This is only need for the KernelTraceControl
        /// case where the map information is logged as special events and can't be looked up with TDH APIs.  
        /// </summary>
        internal static DynamicTraceEventData TryLookupWorker(TraceEvent unknownEvent, Dictionary<MapKey, IDictionary<long, string>> mapTable = null)
        {
            // Is this a TraceLogging style 
            DynamicTraceEventData ret = null;

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                // Trace logging events are not guaranteed to be on channel 11.
                // Trace logging events will have one of these headers.
                bool hasETWEventInformation = false;
                for (int i = 0; i != unknownEvent.eventRecord->ExtendedDataCount; i++)
                {
                    var extType = unknownEvent.eventRecord->ExtendedData[i].ExtType;
                    if (extType == TraceEventNativeMethods.EVENT_HEADER_EXT_TYPE_EVENT_KEY ||
                        extType == TraceEventNativeMethods.EVENT_HEADER_EXT_TYPE_EVENT_SCHEMA_TL)
                    {
                        hasETWEventInformation = true;
                        break;
                    }
                }


                // TODO cache the buffer?, handle more types, handle structs...
                int buffSize = 9000;
                byte* buffer = (byte*)System.Runtime.InteropServices.Marshal.AllocHGlobal(buffSize);
                int status = TdhGetEventInformation(unknownEvent.eventRecord, 0, null, buffer, &buffSize);
                if (status == 122)      // Buffer too small
                {
                    System.Runtime.InteropServices.Marshal.FreeHGlobal((IntPtr)buffer);
                    buffer = (byte*)System.Runtime.InteropServices.Marshal.AllocHGlobal(buffSize);
                    status = TdhGetEventInformation(unknownEvent.eventRecord, 0, null, buffer, &buffSize);
                }

                if (status == 0)
                {
                    ret = (new TdhEventParser(buffer, buffSize, unknownEvent.eventRecord, mapTable)).ParseEventMetaData();
                    if (ret != null)
                    {
                        ret.containsSelfDescribingMetadata = hasETWEventInformation;
                    }
                }

                System.Runtime.InteropServices.Marshal.FreeHGlobal((IntPtr)buffer);
            }

            return ret;
        }

        /// <summary>
        /// TdhEventParser takes the Trace Diagnostics Helper (TDH) TRACE_EVENT_INFO structure and
        /// (passed as a byte*) and converts it to a DynamicTraceEventData which which 
        /// can be used to parse events of that type.   You first create TdhEventParser and then
        /// call ParseEventMetaData to do the parsing.  
        /// </summary>
        internal class TdhEventParser
        {
            /// <summary>
            /// Creates a new parser from the TRACE_EVENT_INFO held in 'eventInfo'.  Use
            /// ParseEventMetaData to then parse it into a DynamicTraceEventData structure.
            /// eventInfoLength is the length in bytes of the buffer pointed to by 'eventInfo'; every offset and array
            /// extent contained in the TRACE_EVENT_INFO is bounds-checked against this length before being dereferenced.
            /// eventRecord can be null and mapTable if present allow the parser to resolve maps (enums), and can be null.
            /// </summary>
            public TdhEventParser(byte* eventInfo, int eventInfoLength, TraceEventNativeMethods.EVENT_RECORD* eventRecord, Dictionary<MapKey, IDictionary<long, string>> mapTable)
            {
                eventBuffer = eventInfo;
                this.eventInfo = (TRACE_EVENT_INFO*)eventInfo;
                this.eventInfoLength = eventInfoLength;
                propertyInfos = &this.eventInfo->EventPropertyInfoArray;
                this.eventRecord = eventRecord;
                this.mapTable = mapTable;
            }

            /// <summary>
            /// Actually performs the parsing of the TRACE_EVENT_INFO passed in the constructor
            /// </summary>
            /// <returns></returns>
            public DynamicTraceEventData ParseEventMetaData()
            {
                if (!ValidateEventInfo(eventInfo, eventInfoLength))
                {
                    return null;
                }

                EVENT_PROPERTY_INFO* propertyInfos = &eventInfo->EventPropertyInfoArray;
                string taskName = null;
                if (eventInfo->TaskNameOffset != 0)
                {
                    taskName = ReadString(eventInfo->TaskNameOffset);
                    if (taskName != null)
                    {
                        taskName = MakeLegalIdentifier(taskName);
                    }
                }

                string opcodeName = null;
                if (eventInfo->OpcodeNameOffset != 0)
                {
                    opcodeName = ReadString(eventInfo->OpcodeNameOffset);
                    if (opcodeName != null)
                    {
                        if (opcodeName.StartsWith("win:"))
                        {
                            opcodeName = opcodeName.Substring(4);
                        }

                        opcodeName = MakeLegalIdentifier(opcodeName);
                    }
                }

                string providerName = "UnknownProvider";
                if (eventInfo->ProviderNameOffset != 0)
                {
                    providerName = ReadString(eventInfo->ProviderNameOffset) ?? providerName;
                }

                var eventID = eventInfo->EventDescriptor.Id;
                // Mark it as a classic event if necessary. 
                if (eventInfo->DecodingSource == 1) // means it is from MOF (Classic)
                {
                    eventID = (int)TraceEventID.Illegal;
                }

                var newTemplate = new DynamicTraceEventData(null, eventID,
                    eventInfo->EventDescriptor.Task, taskName,
                    eventInfo->EventGuid,
                    eventInfo->EventDescriptor.Opcode, opcodeName,
                    eventInfo->ProviderGuid, providerName);

                if (eventID == (int)TraceEventID.Illegal)
                {
                    newTemplate.lookupAsClassic = true;
                }

                if (eventInfo->EventMessageOffset != 0)
                {
                    newTemplate.MessageFormat = ReadString(eventInfo->EventMessageOffset);
                }

                Debug.WriteLine("In TdhEventParser for event" + providerName + "/" + taskName + "/" + opcodeName + " with " + eventInfo->TopLevelPropertyCount + " fields");
                DynamicTraceEventData.PayloadFetchClassInfo fields = ParseFields(0, eventInfo->TopLevelPropertyCount);
                if (fields == null)
                {
                    return null;
                }

                newTemplate.payloadNames = fields.FieldNames;
                newTemplate.payloadFetches = fields.FieldFetches;

                return newTemplate;      // return this as the event template for this lookup. 
            }

            /// <summary>
            /// Parses at most 'maxFields' fields starting at the current position.  
            /// Will return the parse fields in 'payloadNamesRet' and 'payloadFetchesRet'
            /// Will return true if successful, false means an error occurred.  
            /// </summary>
            private DynamicTraceEventData.PayloadFetchClassInfo ParseFields(int startField, int numFields)
            {
                _totalFieldsParsed = 0;
                return ParseFields(startField, numFields, 0);
            }

            private DynamicTraceEventData.PayloadFetchClassInfo ParseFields(int startField, int numFields, int recursionDepth)
            {
                if (!ValidateFieldRange(startField, numFields) || recursionDepth > MaxParseFieldRecursionDepth)
                {
                    return null;
                }

                ushort fieldOffset = 0;
                var fieldNames = new List<string>(numFields);
                var fieldFetches = new List<DynamicTraceEventData.PayloadFetch>(numFields);

                for (int curField = 0; curField < numFields; curField++)
                {
                    // Bound the *total* number of fields parsed across all recursion frames.  In well-formed
                    // metadata struct membership partitions the property array, so every property is parsed
                    // exactly once and the cumulative count never exceeds PropertyCount.  A crafted blob whose
                    // structs reference overlapping/shared ranges would otherwise re-parse properties and blow
                    // up exponentially (the depth cap below bounds depth, not total work).  Exceeding
                    // PropertyCount therefore proves the metadata is malformed, so reject the whole template.
                    if (++_totalFieldsParsed > eventInfo->PropertyCount)
                    {
                        return null;
                    }

                    DynamicTraceEventData.PayloadFetch propertyFetch = new DynamicTraceEventData.PayloadFetch();
                    var propertyInfo = &propertyInfos[curField + startField];
                    var propertyName = ReadString(propertyInfo->NameOffset) ?? string.Empty;
                    // Remove anything that does not look like an ID (.e.g space)
                    propertyName = Regex.Replace(propertyName, "[^A-Za-z0-9_]", "");

                    // If it is an array, the field offset starts over at 0 because they are 
                    // describing the ELMEMENT not the array and thus each element starts at 0
                    // Strings do NOT describe the element and thus don't get this treatment. 
                    var arrayFieldOffset = fieldOffset;
                    if ((propertyInfo->Flags & (PROPERTY_FLAGS.ParamCount | PROPERTY_FLAGS.ParamLength)) != 0 &&
                        propertyInfo->InType != TdhInputType.UnicodeString && propertyInfo->InType != TdhInputType.AnsiString)
                    {
                        fieldOffset = 0;
                    }

                    // Is this a nested struct?
                    if ((propertyInfo->Flags & PROPERTY_FLAGS.Struct) != 0)
                    {
                        int numStructFields = propertyInfo->NumOfStructMembers;
                        Debug.WriteLine("   " + propertyName + " Is a nested type with " + numStructFields + " fields {");
                        DynamicTraceEventData.PayloadFetchClassInfo classInfo = ParseFields(propertyInfo->StructStartIndex, numStructFields, recursionDepth + 1);
                        if (classInfo == null)
                        {
                            Debug.WriteLine("    Failure parsing nested struct.");
                            return null;
                        }
                        Debug.WriteLine(" } " + propertyName + " Nested struct completes.");
                        propertyFetch = DynamicTraceEventData.PayloadFetch.StructPayloadFetch(fieldOffset, classInfo);
                    }
                    else // A normal type
                    {
                        propertyFetch = new DynamicTraceEventData.PayloadFetch(fieldOffset, propertyInfo->InType, propertyInfo->OutType);
                        if (propertyFetch.Size == DynamicTraceEventData.UNKNOWN_SIZE)
                        {
                            Trace.WriteLine("    Unknown type for  " + propertyName + " " + propertyInfo->InType.ToString() + " fields from here will be missing.");
                            goto Exit;
                        }

                        // Deal with any maps (bit fields or enumerations)
                        if (propertyInfo->MapNameOffset != 0)
                        {
                            string mapName = ReadString(propertyInfo->MapNameOffset);

                            // If the map name is out of range we simply skip the map and parse the field
                            // as its underlying integer type rather than rejecting the whole event.
                            if (mapName != null)
                            {
                                // Normal case, you can look up the enum information immediately. 
                                if (eventRecord != null)
                                {
                                    int buffSize = 84000;  // TODO this is inefficient (and incorrect for very large enums).  
                                    byte* enumBuffer = (byte*)System.Runtime.InteropServices.Marshal.AllocHGlobal(buffSize);

                                    EVENT_MAP_INFO* enumInfo = (EVENT_MAP_INFO*)enumBuffer;
                                    var hr = TdhGetEventMapInformation(eventRecord, mapName, enumInfo, ref buffSize);
                                    if (hr == 0)
                                    {
                                        propertyFetch.Map = ParseMap(enumInfo, enumBuffer, buffSize);
                                    }

                                    System.Runtime.InteropServices.Marshal.FreeHGlobal((IntPtr)enumBuffer);
                                }
                                else
                                {
                                    // This is the kernelTraceControl case,  the map information will be provided
                                    // later, so we have to set up a LAZY map which will be evaluated when we need the
                                    // enum (giving time for the enum definition to be processed. 
                                    var mapKey = new MapKey(eventInfo->ProviderGuid, mapName);

                                    // Set the map to be a lazyMap, which is a Func that returns a map.  
                                    Func<IDictionary<long, string>> lazyMap = delegate ()
                                    {
                                        IDictionary<long, string> map = null;
                                        if (mapTable != null)
                                        {
                                            mapTable.TryGetValue(mapKey, out map);
                                        }

                                        return map;
                                    };
                                    propertyFetch.LazyMap = lazyMap;
                                }
                            }
                        }
                    }

                    // is this dynamically sized with another field specifying the length?
                    // Is it an array (binary and not a struct) (seems InType is not valid if property is a struct, so need to test for both.
                    if ((propertyInfo->Flags & (PROPERTY_FLAGS.ParamCount | PROPERTY_FLAGS.ParamLength | PROPERTY_FLAGS.ParamFixedCount)) != 0 || propertyInfo->CountOrCountIndex > 1 || (propertyInfo->InType == TdhInputType.Binary && (propertyInfo->Flags & PROPERTY_FLAGS.Struct) == 0))
                    {
                        // silliness where if it is a byte[] they use Length otherwise they use count.  Normalize it.  
                        var countOrCountIndex = propertyInfo->CountOrCountIndex;
                        if ((propertyInfo->Flags & PROPERTY_FLAGS.ParamLength) != 0 || propertyInfo->InType == TdhInputType.Binary)
                        {
                            countOrCountIndex = propertyInfo->LengthOrLengthIndex;
                        }

                        ushort fixedCount = 0;
                        ushort arraySize;
                        if ((propertyInfo->Flags & (PROPERTY_FLAGS.ParamFixedLength | PROPERTY_FLAGS.ParamFixedCount)) != 0)
                        {
                            fixedCount = countOrCountIndex;
                            arraySize = fixedCount;
                        }
                        else
                        {
                            // We only support the case where the length/count is right before the array.   We remove this field
                            // and use the PREFIX size to indicate that the size of the array is determined by the 32 or 16 bit number before 
                            // the array data.   
                            if (countOrCountIndex == startField + curField - 1)
                            {
                                var lastFieldIdx = fieldFetches.Count - 1;
                                if (lastFieldIdx < 0)
                                {
                                    // Malformed metadata: the count index points before the current (nested) parse
                                    // frame, so there is no preceding field in this frame to consume as the prefix.
                                    // Reject the template rather than indexing fieldFetches[-1] on the untrusted path.
                                    return null;
                                }

                                arraySize = DynamicTraceEventData.COUNTED_SIZE + DynamicTraceEventData.CONSUMES_FIELD + DynamicTraceEventData.ELEM_COUNT;
                                if (fieldFetches[lastFieldIdx].Size == 4)
                                {
                                    arraySize += DynamicTraceEventData.BIT_32;
                                }
                                else if (fieldFetches[lastFieldIdx].Size != 2)
                                {
                                    Trace.WriteLine("WARNING: Unexpected dynamic length size, giving up");
                                    goto Exit;
                                }

                                // remove the previous field (so we have to adjust our offset)
                                if (arrayFieldOffset != ushort.MaxValue)
                                {
                                    arrayFieldOffset -= fieldFetches[lastFieldIdx].Size;
                                }

                                fieldNames.RemoveAt(lastFieldIdx);
                                fieldFetches.RemoveAt(lastFieldIdx);
                            }
                            else
                            {
                                Trace.WriteLine("    Error: Array is variable sized and does not follow  prefix convention.");
                                goto Exit;
                            }
                        }

                        // Strings are treated specially (we don't treat them as an array of chars).  
                        // They don't need an arrayFetch but DO need set the size and offset appropriately
                        if (propertyFetch.Type == typeof(string))
                        {
                            // This is a string with its size determined by another field.   Set the size
                            // based on 'arraySize' but preserver the IS_ANSI that we got from looking at the tdhInType.  
                            propertyFetch.Size = (ushort)(arraySize | (propertyFetch.Size & DynamicTraceEventData.IS_ANSI));
                            propertyFetch.Offset = arrayFieldOffset;
                        }
                        else
                        {
                            Debug.WriteLine("     Field is an array of size " + ((fixedCount != 0) ? fixedCount.ToString() : "VARIABLE") + " of type " + ((propertyFetch.Type ?? typeof(void))) + " at offset " + arrayFieldOffset.ToString("x"));
                            if (fixedCount != 0)
                            {
                                // Use FixedCountArrayPayloadFetch so that Size is set to the total byte size
                                // (fixedCount * element.Size) rather than just the element count, ensuring that
                                // subsequent field offsets are computed correctly.
                                propertyFetch = DynamicTraceEventData.PayloadFetch.FixedCountArrayPayloadFetch(arrayFieldOffset, propertyFetch, fixedCount, projectCharArrayAsString:false);
                            }
                            else
                            {
                                propertyFetch = DynamicTraceEventData.PayloadFetch.ArrayPayloadFetch(arrayFieldOffset, propertyFetch, arraySize, 0, projectCharArrayAsString:false);
                            }
                        }

                        fieldOffset = ushort.MaxValue;           // Indicate that the next offset must be computed at run time. 
                    }

                    fieldFetches.Add(propertyFetch);
                    fieldNames.Add(propertyName);
                    var size = propertyFetch.Size;
                    Debug.WriteLine("    Got TraceLogging Field " + propertyName + " " + (propertyFetch.Type ?? typeof(void)) + " size " + size.ToString("x") + " offset " + fieldOffset.ToString("x") + " (void probably means array)");

                    Debug.Assert(0 < size);
                    if (size >= DynamicTraceEventData.SPECIAL_SIZES)
                    {
                        fieldOffset = ushort.MaxValue;           // Indicate that the offset must be computed at run time. 
                    }
                    else if (fieldOffset != ushort.MaxValue)
                    {
                        Debug.Assert(fieldOffset + size < ushort.MaxValue);
                        fieldOffset += size;
                    }
                }

                Exit:
                var ret = new DynamicTraceEventData.PayloadFetchClassInfo() { FieldNames = fieldNames.ToArray(), FieldFetches = fieldFetches.ToArray() };
                return ret; ;
            }

            // Parses a EVENT_MAP_INFO into a Dictionary for a Value map or a SortedDictionary for a Bitmap.
            // 'enumBufferLength' is the length in bytes of the buffer pointed to by 'enumBuffer'; every offset and array
            // extent contained in the EVENT_MAP_INFO is bounds-checked against this length before being dereferenced.
            // Returns null if it does not know how to parse it or if the metadata fails validation.
            internal static unsafe IDictionary<long, string> ParseMap(EVENT_MAP_INFO* enumInfo, byte* enumBuffer, int enumBufferLength)
            {
                if (enumInfo == null || !ValidateRange(enumBufferLength, 0, EventMapInfoEntryArrayOffset))
                {
                    return null;
                }

                // We only support manifest enums for now.
                if (enumInfo->Flag != MAP_FLAGS.EVENTMAP_INFO_FLAG_MANIFEST_VALUEMAP &&
                    enumInfo->Flag != MAP_FLAGS.EVENTMAP_INFO_FLAG_MANIFEST_BITMAP)
                {
                    return null;
                }

                // The entry array must fit within the buffer before we can index into it below.
                if (enumInfo->EntryCount < 0 ||
                    !ValidateRange(enumBufferLength, EventMapInfoEntryArrayOffset, (long)enumInfo->EntryCount * EventMapEntrySize))
                {
                    return null;
                }

                IDictionary<long, string> map = (enumInfo->Flag == MAP_FLAGS.EVENTMAP_INFO_FLAG_MANIFEST_VALUEMAP)
                    ? (IDictionary<long, string>)new Dictionary<long, string>()
                    : new SortedDictionary<long, string>();

                EVENT_MAP_ENTRY* mapEntries = &enumInfo->MapEntryArray;
                for (int k = 0; k < enumInfo->EntryCount; k++)
                {
                    string valueName;
                    if (!TryReadUnicodeString(enumBuffer, mapEntries[k].NameOffset, enumBufferLength, out valueName) || valueName == null)
                    {
                        return null;
                    }

                    map[mapEntries[k].Value] = valueName.Trim();
                }

                return map;
            }

            // Reads the map's name (EVENT_MAP_INFO.NameOffset) from 'enumBuffer', bounds-checked against
            // 'enumBufferLength'.  Returns false if the name offset is missing or out of range.
            internal static unsafe bool TryReadMapName(EVENT_MAP_INFO* enumInfo, byte* enumBuffer, int enumBufferLength, out string mapName)
            {
                mapName = null;
                return enumInfo != null &&
                    ValidateRange(enumBufferLength, 0, EventMapInfoEntryArrayOffset) &&
                    enumInfo->NameOffset != 0 &&
                    TryReadUnicodeString(enumBuffer, enumInfo->NameOffset, enumBufferLength, out mapName);
            }

            // Validates the fixed-size TRACE_EVENT_INFO header and that the declared property array fits within
            // the buffer.  This is the minimum required before ParseFields can safely index into the property
            // array; individual string offsets and field ranges are bounds-checked at the point they are read.
            internal static bool ValidateEventInfo(TRACE_EVENT_INFO* eventInfo, int eventInfoLength)
            {
                if (eventInfo == null || !ValidateRange(eventInfoLength, 0, TraceEventInfoPropertyArrayOffset))
                {
                    return false;
                }

                if (eventInfo->PropertyCount < 0 ||
                    eventInfo->TopLevelPropertyCount < 0 ||
                    eventInfo->TopLevelPropertyCount > eventInfo->PropertyCount)
                {
                    return false;
                }

                return ValidateRange(eventInfoLength, TraceEventInfoPropertyArrayOffset, (long)eventInfo->PropertyCount * EventPropertyInfoSize);
            }

            private bool ValidateFieldRange(int startField, int numFields)
            {
                return startField >= 0 &&
                    numFields >= 0 &&
                    startField <= eventInfo->PropertyCount &&
                    numFields <= eventInfo->PropertyCount - startField;
            }

            private string ReadString(int offset)
            {
                string value;
                return TryReadUnicodeString(eventBuffer, offset, eventInfoLength, out value) ? value : null;
            }

            // Returns true if [offset, offset + size) lies entirely within a buffer of 'bufferLength' bytes.
            internal static bool ValidateRange(int bufferLength, int offset, long size)
            {
                return bufferLength >= 0 &&
                    offset >= 0 &&
                    size >= 0 &&
                    offset <= bufferLength &&
                    size <= bufferLength - offset;
            }

            // Reads a null-terminated Unicode string starting at 'offset' in 'buffer', refusing to read past
            // 'bufferLength'.  An offset of 0 means the string is absent (returns true with a null value); any
            // other offset that is out of range or lacks a terminator within the buffer returns false.
            internal static unsafe bool TryReadUnicodeString(byte* buffer, int offset, int bufferLength, out string value)
            {
                value = null;
                if (offset == 0)
                {
                    return true;
                }

                if (!ValidateRange(bufferLength, offset, sizeof(char)))
                {
                    return false;
                }

                for (int i = offset; i <= bufferLength - sizeof(char); i += sizeof(char))
                {
                    if (buffer[i] == 0 && buffer[i + 1] == 0)
                    {
                        value = new string((char*)(&buffer[offset]));
                        return true;
                    }
                }

                return false;
            }

            #region private
            private const int MaxParseFieldRecursionDepth = 32;
            private int _totalFieldsParsed;          // cumulative fields parsed across all ParseFields frames; bounds total work
            private static readonly int TraceEventInfoPropertyArrayOffset = (int)Marshal.OffsetOf(typeof(TRACE_EVENT_INFO), "EventPropertyInfoArray");
            private static readonly int EventPropertyInfoSize = Marshal.SizeOf(typeof(EVENT_PROPERTY_INFO));
            private static readonly int EventMapInfoEntryArrayOffset = (int)Marshal.OffsetOf(typeof(EVENT_MAP_INFO), "MapEntryArray");
            private static readonly int EventMapEntrySize = Marshal.SizeOf(typeof(EVENT_MAP_ENTRY));
            private TRACE_EVENT_INFO* eventInfo;
            private TraceEventNativeMethods.EVENT_RECORD* eventRecord;
            private Dictionary<MapKey, IDictionary<long, string>> mapTable;     // table of enums that have defined. 
            private EVENT_PROPERTY_INFO* propertyInfos;
            private byte* eventBuffer;                           // points at the eventInfo, but in increments of bytes 
            private int eventInfoLength;
            #endregion // private
        }

        [DllImport("tdh.dll")]
        internal static extern int TdhGetEventInformation(
            TraceEventNativeMethods.EVENT_RECORD* pEvent,
            uint TdhContextCount,
            void* pTdhContext,
            byte* pBuffer,
            int* pBufferSize);


        [DllImport("tdh.dll", CharSet = CharSet.Unicode)]
        internal static extern int TdhGetEventMapInformation(
            TraceEventNativeMethods.EVENT_RECORD* pEvent,
            string pMapName,
            EVENT_MAP_INFO* info,
            ref int infoSize
        );

        [DllImport("tdh.dll")]
        internal static extern int TdhEnumerateManifestProviderEvents(
            in Guid Guid,
            [Out] byte[] pBuffer, // PROVIDER_EVENT_INFO*
            ref int pBufferSize
        );

        [DllImport("tdh.dll")]
        internal static extern int TdhGetManifestEventInformation(
            in Guid Guid,
            in EVENT_DESCRIPTOR eventDesc,
            [Out] byte[] pBuffer, // TRACE_EVENT_INFORMATION*
            ref int pBufferSize
        );

        // https://learn.microsoft.com/windows/win32/etw/tdhgetalleventsinformation - exported by tdh.dll but not
        // declared in an SDK header.
        [DllImport("tdh.dll")]
        internal static extern int TdhGetAllEventsInformation(
            TraceEventNativeMethods.EVENT_RECORD* pEvent,
            IntPtr pWbemService,
            out int pIndex,
            out int pCount,
            byte* pBuffer, // PTRACE_EVENT_INFO[], followed by the TRACE_EVENT_INFOs they point to
            ref int pBufferSize
        );

        [Flags]
        internal enum MAP_FLAGS
        {
            EVENTMAP_INFO_FLAG_MANIFEST_VALUEMAP = 1,
            EVENTMAP_INFO_FLAG_MANIFEST_BITMAP = 2,
            EVENTMAP_INFO_FLAG_MANIFEST_PATTERNMAP = 4,
            EVENTMAP_INFO_FLAG_WBEM_VALUEMAP = 8,
            EVENTMAP_INFO_FLAG_WBEM_BITMAP = 16,
            EVENTMAP_INFO_FLAG_WBEM_FLAG = 32,
            EVENTMAP_INFO_FLAG_WBEM_NO_MAP = 64
        };

        [StructLayout(LayoutKind.Sequential)]
        internal struct EVENT_MAP_ENTRY
        {
            public int NameOffset;
            public int Value;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct EVENT_MAP_INFO
        {
            public int NameOffset;
            public MAP_FLAGS Flag;
            public int EntryCount;
            public int ValueType;                  // I don't expect patterns, I expect this to be 0 (which means normal enums).  
            public EVENT_MAP_ENTRY MapEntryArray;  // Actually an array, this is the first element.  
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct TRACE_EVENT_INFO
        {
            public Guid ProviderGuid;
            public Guid EventGuid;
            public EVENT_DESCRIPTOR EventDescriptor;
            public int DecodingSource;
            public int ProviderNameOffset;
            public int LevelNameOffset;
            public int ChannelNameOffset;
            public int KeywordsNameOffset;
            public int TaskNameOffset;
            public int OpcodeNameOffset;
            public int EventMessageOffset;
            public int ProviderMessageOffset;
            public int BinaryXmlOffset;
            public int BinaryXmlSize;
            public int ActivityIDNameOffset;
            public int RelatedActivityIDNameOffset;
            public int PropertyCount;
            public int TopLevelPropertyCount;
            public int Flags;
            public EVENT_PROPERTY_INFO EventPropertyInfoArray;  // Actually an array, this is the first element.  
        }

        public struct EVENT_DESCRIPTOR
        {
            public ushort Id;
            public byte Version;
            public byte Channel;
            public byte Level;
            public byte Opcode;
            public ushort Task;
            public ulong Keyword;
        }

        internal struct EVENT_PROPERTY_INFO
        {
            public PROPERTY_FLAGS Flags;
            public int NameOffset;

            // These are valid if Flags & Struct not set.
            public TdhInputType InType;
            public TdhOutputType OutType;
            public int MapNameOffset;

            // These are valid if Flags & Struct is set.
            public int StructStartIndex
            {
                get
                {
                    System.Diagnostics.Debug.Assert((Flags & PROPERTY_FLAGS.Struct) != 0);
                    return (ushort)InType;
                }
            }
            public int NumOfStructMembers
            {
                get
                {
                    System.Diagnostics.Debug.Assert((Flags & PROPERTY_FLAGS.Struct) != 0);
                    return (ushort)OutType;
                }
            }

            // Normally Count is 1 (thus every field in an array, it is just that most array have fixed size of 1)
            public ushort CountOrCountIndex;                // Flags & ParamFixedLength determines if it count, otherwise countIndex 
                                                            // Normally Length is the size of InType (thus is fixed), but can be variable for blobs.
            public ushort LengthOrLengthIndex;              // Flags & ParamLength determines if it lengthIndex otherwise it is the length InType
            public int Reserved;
        }

        [Flags]
        internal enum PROPERTY_FLAGS
        {
            None = 0,
            Struct = 0x1,
            ParamLength = 0x2,
            ParamCount = 0x4,
            WbemXmlFragment = 0x8,
            ParamFixedLength = 0x10,
            ParamFixedCount = 0x20
        }

        internal enum TdhInputType : ushort
        {
            Null,
            UnicodeString,
            AnsiString,
            Int8,
            UInt8,
            Int16,
            UInt16,
            Int32,
            UInt32,
            Int64,
            UInt64,
            Float,
            Double,
            Boolean,
            Binary,
            GUID,
            Pointer,
            FILETIME,
            SYSTEMTIME,
            SID,
            HexInt32,
            HexInt64,
            CountedUnicodeString,
            CountedAnsiString,
            Reserved,
            CountedBinary,              // End of winmeta intypes

            CountedString = 300,        // Start of TDH intypes for WBEM
            WbemCountedAnsiString,
            ReversedCountedString,
            ReversedCountedAnsiString,
            NonNullTerminatedString,
            NonNullTerminatedAnsiString,
            UnicodeChar,
            AnsiChar,
            SizeT,
            HexDump,
            WbemSID
        };

        internal enum TdhOutputType : ushort
        {
            Null,
            String,
            Datetime,
            Byte,
            UnsignedByte,
            Short,
            UnsignedShort,
            Int,
            UnsignedInt,
            Long,
            UnsignedLong,
            Float,
            Double,
            Boolean,
            Guid,
            HexBinary,
            HexInt8,
            HexInt16,
            HexInt32,
            HexInt64,
            Pid,
            Tid,
            Port,
            Ipv4,
            Ipv6,
            SocketAddress,
            CimDateTime,
            EtwTime,
            Xml,
            ErrorCode,
            Win32Error,
            NtStatus,
            HResult,
            CultureInsensitiveDateTime,
            JSON,
            UTF8,
            Pkcs7WithTypeInfo,
            CodePointer,
            DateTimeUtc,                // End of winmeta outtypes.
            ReducedString = 300,        // Start of TDH outtypes for WBEM.
            NoPrint,
        };

        // win:EventlogClassic in winmeta.xml: events that keep their Event Log (ReportEvent) message ids.
        private const ulong WINEVENT_KEYWORD_EVENTLOG_CLASSIC = 0x80000000000000;
        #endregion
    }

    /// <summary>
    /// ExternalTraceEventParser is an abstract class that acts as a parser for any 'External' resolution
    /// This include the TDH (RegisteredTraceEventParser) as well as the WPPTraceEventParser.   
    /// </summary>
    public abstract unsafe class ExternalTraceEventParser : TraceEventParser
    {
        /// <summary>
        /// Create a new ExternalTraceEventParser and attach it to the given TraceEventSource
        /// </summary>
        protected unsafe ExternalTraceEventParser(TraceEventSource source, bool dontRegister = false)
            : base(source, dontRegister)
        {
            m_state = (ExternalTraceEventParserState)StateObject;
            if (m_state == null)
            {
                StateObject = m_state = new ExternalTraceEventParserState();
                m_state.m_templates = new Dictionary<TraceEvent, DynamicTraceEventData>(new ExternalTraceEventParserState.TraceEventComparer());

                this.source.RegisterUnhandledEvent(delegate (TraceEvent unknown)
                {
                    // See if we already have this definition 
                    DynamicTraceEventData parsedTemplate = null;

                    if (!m_state.m_templates.TryGetValue(unknown, out parsedTemplate))
                    {
                        parsedTemplate = TryLookup(unknown);
                        if (parsedTemplate == null)
                        {
                            m_state.m_templates.Add(unknown.Clone(), null);         // add an entry to remember that we tried and failed.  
                        }
                    }
                    if (parsedTemplate == null)
                    {
                        return false;
                    }

                    // registeredWithTraceEventSource is a fail safe.   Basically if you added yourself to the table
                    // (In OnNewEventDefinition) then you should not come back as unknown, however because of dual events
                    // and just general fragility we don't want to rely on that.  So we keep a bit and ensure that we
                    // only add the event definition once.  
                    if (!parsedTemplate.registeredWithTraceEventSource)
                    {
                        parsedTemplate.registeredWithTraceEventSource = true;
                        bool ret = OnNewEventDefintion(parsedTemplate, false) == EventFilterResponse.AcceptEvent;

                        // If we have subscribers, notify them as well.  
                        var newEventDefinition = NewEventDefinition;
                        if (newEventDefinition != null)
                        {
                            ret |= (NewEventDefinition(parsedTemplate, false) == EventFilterResponse.AcceptEvent);
                        }

                        return ret;
                    }
                    return false;
                });
            }
        }

        /// <summary>
        /// Override.  
        /// </summary>
        public override bool IsStatic { get { return false; } }

        #region private
        internal Func<TraceEvent, bool, EventFilterResponse> NewEventDefinition;

        /// <summary>
        /// Override
        /// </summary>
        protected override string GetProviderName()
        {
            // We handle more than one provider, so the convention is to return null. 
            return null;
        }

        /// <summary>
        /// Returns true if the RegisteredTraceEventParser would return 'template' in EnumerateTemplates
        /// </summary>
        internal bool HasDefinitionForTemplate(TraceEvent template)
        {
            if (m_state == null)
            {
                m_state = (ExternalTraceEventParserState)StateObject;
            }

            if (m_state != null)
            {
                return m_state.m_templates.ContainsKey(template);
            }

            return false;
        }

        /// <summary>
        /// override
        /// </summary>
        protected internal override void EnumerateTemplates(Func<string, string, EventFilterResponse> eventsToObserve, Action<TraceEvent> callback)
        {
            // Normally state is setup in the constructor, but call can be invoked before the constructor has finished, 
            if (m_state == null)
            {
                m_state = (ExternalTraceEventParserState)StateObject;
            }

            if (m_state != null)
            {
                foreach (var template in m_state.m_templates.Values)
                {
                    if (template == null)
                    {
                        continue;
                    }

                    if (eventsToObserve == null || eventsToObserve(template.ProviderName, template.EventName) == EventFilterResponse.AcceptEvent)
                    {
                        callback(template);
                    }
                }
            }
        }

        /// <summary>
        /// Register 'template' so that if there are any subscriptions to template they get registered with the source.    
        /// </summary>
        internal override EventFilterResponse OnNewEventDefintion(TraceEvent template, bool mayHaveExistedBefore)
        {
            m_state.m_templates[template] = (DynamicTraceEventData)template;
            return base.OnNewEventDefintion(template, mayHaveExistedBefore);
        }

        internal abstract DynamicTraceEventData TryLookup(TraceEvent unknownEvent);

        internal ExternalTraceEventParserState m_state;

        internal Dictionary<MapKey, IDictionary<long, string>> MapTable
        {
            get
            {
                if (m_maps == null)
                {
                    m_maps = new Dictionary<MapKey, IDictionary<long, string>>();
                }

                return m_maps;
            }
        }

        private Dictionary<MapKey, IDictionary<long, string>> m_maps;       // Any maps (enums or bitsets) defined by KernelTraceControl events.  

        #endregion
    }

    #region internal classes
    /// <summary>
    /// Used to look up Enums (provider x enumName);  Very boring class.  
    /// </summary>
    internal class MapKey : IEquatable<MapKey>
    {
        public MapKey(Guid providerID, string mapName)
        {
            ProviderID = providerID;
            MapName = mapName;
        }
        public Guid ProviderID;
        public string MapName;

        public override int GetHashCode()
        {
            return MapName.GetHashCode() + ProviderID.GetHashCode();
        }
        public override bool Equals(object obj)
        {
            var asEnumKey = obj as MapKey;
            return asEnumKey != null && Equals(asEnumKey);
        }

        public bool Equals(MapKey other)
        {
            return ProviderID == other.ProviderID && MapName == other.MapName;
        }
    }


    /// <summary>
    /// TDHDynamicTraceEventParserState represents the state of a  TDHDynamicTraceEventParser that needs to be
    /// serialized to a log file.  It does NOT include information about what events are chosen but DOES contain
    /// any other necessary information that came from the ETL data file or the OS TDH APIs.  
    /// </summary>
    internal class ExternalTraceEventParserState : IFastSerializable
    {
        public ExternalTraceEventParserState() { }

        // This is set of all dynamic event templates that this parser has TRIED to resolve.  If resolution 
        // failed then the value is null, otherwise it is the same as the key.   
        internal Dictionary<TraceEvent, DynamicTraceEventData> m_templates;

        /// <summary>
        /// This defines what it means to be the same event.   For manifest events it means provider and event ID
        /// for classic, it means that taskGuid and opcode match.  
        /// </summary>
        internal class TraceEventComparer : IEqualityComparer<TraceEvent>
        {
            public bool Equals(TraceEvent x, TraceEvent y)
            {
                Debug.Assert(!(x.lookupAsWPP && x.lookupAsClassic));
                if (x.lookupAsClassic != y.lookupAsClassic)
                {
                    return false;
                }

                if (x.lookupAsWPP != y.lookupAsWPP)
                {
                    return false;
                }

                if (x.lookupAsClassic)
                {
                    Debug.Assert(x.taskGuid != Guid.Empty && y.taskGuid != Guid.Empty);
                    return (x.taskGuid == y.taskGuid) && (x.Opcode == y.Opcode);
                }
                else if (x.lookupAsWPP)
                {
                    Debug.Assert(x.taskGuid != Guid.Empty && y.taskGuid != Guid.Empty);
                    return (x.taskGuid == y.taskGuid) && (x.ID == y.ID);
                }
                else
                {
                    Debug.Assert(x.ProviderGuid != Guid.Empty && y.ProviderGuid != Guid.Empty);
                    return (x.ProviderGuid == y.ProviderGuid) && (x.ID == y.ID);
                }
            }
            public int GetHashCode(TraceEvent obj)
            {
                if (obj.lookupAsClassic)
                {
                    return obj.taskGuid.GetHashCode() + (int)obj.Opcode;
                }
                else if (obj.lookupAsWPP)
                {
                    return obj.taskGuid.GetHashCode() + (int)obj.ID;
                }
                else
                {
                    return obj.ProviderGuid.GetHashCode() + (int)obj.ID;
                }
            }
        }

        #region IFastSerializable Members
        /// <summary>
        /// Implements IFastSerializable interface
        /// </summary>
        public virtual void ToStream(Serializer serializer)
        {
            // Calculate the count.  
            var count = 0;
            foreach (var template in m_templates.Values)
            {
                if (template != null)
                {
                    count++;
                }
            }

            serializer.Write(count);
            foreach (var template in m_templates.Values)
            {
                if (template != null)
                {
#if DEBUG
                    --count;
#endif
                    serializer.Write(template);
                }
            }
            Debug.Assert(count == 0);
        }

        /// <summary>
        /// Implements IFastSerializable interface
        /// </summary>
        public virtual void FromStream(Deserializer deserializer)
        {
            int count;
            deserializer.Read(out count);
            m_templates = new Dictionary<TraceEvent, DynamicTraceEventData>(count, new TraceEventComparer());
            for (int i = 0; i < count; i++)
            {
                DynamicTraceEventData template;
                deserializer.Read(out template);
                m_templates.Add(template, template);
            }
        }
        #endregion
    }

    #endregion
}
