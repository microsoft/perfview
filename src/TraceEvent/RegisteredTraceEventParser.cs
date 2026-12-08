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
        /// Also include the provider's Event Log channels, which are read from the Event Log service.
        /// </summary>
        IncludeChannels = 1,
        /// <summary>
        /// The most complete manifest, which is slower to generate.
        /// </summary>
        IncludeAll = 0xFFFF,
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
        /// <param name="options">What to include in the manifest beyond what TDH describes.</param>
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
        /// <param name="options">What to include in the manifest beyond what TDH describes.</param>
        public static string GetManifestForRegisteredProvider(Guid providerGuid, ManifestGenerationOptions options)
        {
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
            // Templates: KEY is the rendered XML content of the template fields, VALUE is the template name
            Dictionary<string, string> templateIntern = new Dictionary<string, string>(8);

            // Maps: KEY is the map name, VALUE is rendered map XML
            Dictionary<string, string> enumIntern = new Dictionary<string, string>();
            // Maps: KEY is the map name, VALUE is the display name for the map attribute
            Dictionary<string, string> enumDisplayNames = new Dictionary<string, string>();
            List<KeyValuePair<string, string>> enumLocalizations = new List<KeyValuePair<string, string>>();
            // Event messages: KEY is the string ID, VALUE is the message
            List<KeyValuePair<string, string>> eventLocalizations = new List<KeyValuePair<string, string>>();

            // Event Log channels, keyed by the channel value in the event descriptors (null if not requested or not an
            // Event Log publisher). Read at the first event, once TDH has shown that the provider has a manifest.
            SortedDictionary<byte, ChannelInfo> channels = null;

            // Track emitted string IDs to prevent duplicates in the stringTable
            HashSet<string> emittedStringIds = new HashSet<string>();

            // Any task names used so far 
            Dictionary<string, int> taskNames = new Dictionary<string, int>();
            // Any opcodes used so far 
            Dictionary<string, int> opcodeNames = new Dictionary<string, int>();
            // This ensures that we have unique event names. 
            Dictionary<string, int> eventNames = new Dictionary<string, int>();

            SortedDictionary<ulong, string> keywords = new SortedDictionary<ulong, string>();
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

                    keywords[keywordItem.Value] = MakeLegalIdentifier(keywordItem.Name);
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
                    int versionDataSize = 0;
                    int loadedVersion = -1;

                    foreach (var descriptor in descriptors)
                    {
                        if (descriptor.Version != loadedVersion && classicVersions.Contains(descriptor.Version))
                        {
                            loadedVersion = descriptor.Version;
                            GetAllEventsInformation(providerGuid, descriptor.Version, ref versionBuffer, ref versionBufferSize, versionEventInfos, out versionDataSize);
                        }

                        IntPtr versionEventInfo;
                        int manifestEventInfoSize = 0;
                        if (!versionEventInfos.TryGetValue(descriptor, out versionEventInfo))
                        {
                            for (; ; )
                            {
                                int size = buffer.Length;
                                status = TdhGetManifestEventInformation(eventRecord.EventHeader.ProviderId, descriptor, buffer, ref size);
                                if (status != 122 || 2_000_000 < size) // 122 == Insufficient buffer keep it under 2Meg
                                {
                                    manifestEventInfoSize = Math.Min(size, buffer.Length);
                                    break;
                                }

                                buffer = new byte[size];
                            }

                            if (status != 0)
                            {
                                continue;
                            }
                        }

                        fixed (byte* manifestEventInfoBuff = buffer)
                        {
                            byte* eventInfoBuff = versionEventInfo != IntPtr.Zero ? (byte*)versionEventInfo : manifestEventInfoBuff;
                            // The bytes TDH returned from this event's TRACE_EVENT_INFO on.
                            int eventInfoSize = manifestEventInfoSize;
                            if (versionEventInfo != IntPtr.Zero)
                            {
                                long offset = eventInfoBuff - versionBuffer;
                                eventInfoSize = 0 <= offset && offset <= versionDataSize ? (int)(versionDataSize - offset) : 0;
                            }
                            var eventInfo = (TRACE_EVENT_INFO*)eventInfoBuff;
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

                                if ((options & ManifestGenerationOptions.IncludeChannels) != 0)
                                {
                                    channels = GetEventLogChannels(providerGuid);
                                }
                            }

                            // Compute task name
                            string taskName = null;
                            if (eventInfo->TaskNameOffset != 0)
                            {
                                taskName = MakeLegalIdentifier((new string((char*)(&eventInfoBuff[eventInfo->TaskNameOffset]))));
                            }
                            if (taskName == null)
                            {
                                taskName = "task_" + eventInfo->EventDescriptor.Task.ToString();
                            }

                            // Ensure task name is unique.  
                            int taskNumForName;
                            if (taskNames.TryGetValue(taskName, out taskNumForName) && taskNumForName != eventInfo->EventDescriptor.Task)
                            {
                                taskName = taskName + "_" + eventInfo->EventDescriptor.Task.ToString();
                            }

                            taskNames[taskName] = eventInfo->EventDescriptor.Task;

                            // Compute opcode name
                            string opcodeName = "";
                            if (eventInfo->EventDescriptor.Opcode != 0)
                            {
                                if (eventInfo->OpcodeNameOffset != 0)
                                {
                                    opcodeName = MakeLegalIdentifier((new string((char*)(&eventInfoBuff[eventInfo->OpcodeNameOffset]))));
                                }
                                else
                                {
                                    opcodeName = "opcode_" + eventInfo->EventDescriptor.Opcode.ToString();
                                }
                            }

                            // Ensure opcode name is unique.  
                            int opcodeNumForName;
                            if (opcodeNames.TryGetValue(opcodeName, out opcodeNumForName) && opcodeNumForName != eventInfo->EventDescriptor.Opcode)
                            {
                                // If we did not find a name, use 'opcode and the disambiguator
                                if (eventInfo->OpcodeNameOffset == 0)
                                {
                                    opcodeName = "opcode";
                                }

                                opcodeName = opcodeName + "_" + eventInfo->EventDescriptor.Task.ToString() + "_" + eventInfo->EventDescriptor.Opcode.ToString();
                            }
                            opcodeNames[opcodeName] = eventInfo->EventDescriptor.Opcode;

                            // And event name 
                            string eventName = taskName;
                            if (!taskName.EndsWith(opcodeName, StringComparison.OrdinalIgnoreCase))
                            {
                                eventName += Capitalize(opcodeName);
                            }

                            // Ensure uniqueness of the event name
                            int eventNumForName;
                            if (eventNames.TryGetValue(eventName, out eventNumForName) && eventNumForName != eventInfo->EventDescriptor.Id)
                            {
                                eventName = eventName + eventInfo->EventDescriptor.Id.ToString();
                            }

                            eventNames[eventName] = eventInfo->EventDescriptor.Id;

                            // Get task information
                            TaskInfo taskInfo;
                            if (!tasks.TryGetValue(eventInfo->EventDescriptor.Task, out taskInfo))
                            {
                                tasks[eventInfo->EventDescriptor.Task] = taskInfo = new TaskInfo() { Name = taskName };
                            }

                            var symbolName = eventName;
                            if (eventInfo->EventDescriptor.Version > 0)
                            {
                                symbolName += "_V" + eventInfo->EventDescriptor.Version;
                            }

                            // Compute opcode attribute and register non-reserved opcodes with task
                            string opcodeId = null;
                            if (eventInfo->EventDescriptor.Opcode != 0)
                            {
                                if (eventInfo->EventDescriptor.Opcode < 10)       // It is a reserved opcode.  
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
                                    if (taskInfo.Opcodes == null)
                                    {
                                        taskInfo.Opcodes = new SortedDictionary<int, string>();
                                    }

                                    if (!taskInfo.Opcodes.ContainsKey(eventInfo->EventDescriptor.Opcode))
                                    {
                                        taskInfo.Opcodes[eventInfo->EventDescriptor.Opcode] = opcodeId;
                                    }
                                }
                            }
                            
                            // TODO handle cases outside standard levels 
                            string level = null;
                            if ((int)TraceEventLevel.Always <= eventInfo->EventDescriptor.Level && eventInfo->EventDescriptor.Level <= (int)TraceEventLevel.Verbose)
                            {
                                var asLevel = (TraceEventLevel)eventInfo->EventDescriptor.Level;
                                level = "win:" + asLevel;
                            }

                            var keywordStr = GetKeywordStr(keywords, (ulong)eventInfo->EventDescriptor.Keyword);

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
                                    if (eventInfo->EventDescriptor.Version > 0)
                                    {
                                        templateName += "_V" + eventInfo->EventDescriptor.Version;
                                    }

                                    templateIntern[templateContent] = templateName;
                                }
                            }

                            // Only channels that the Event Log API could describe are declared, so only those can be referenced.
                            ChannelInfo channel = null;
                            if (eventInfo->EventDescriptor.Channel != 0 && channels != null)
                            {
                                channels.TryGetValue(eventInfo->EventDescriptor.Channel, out channel);
                            }

                            string messageStringId = null;
                            string message;
                            if (TdhEventParser.TryReadUnicodeString(eventInfoBuff, eventInfo->EventMessageOffset, eventInfoSize, out message) &&
                                message != null)
                            {
                                // TDH appends a space to most manifest messages, including those that already end in one. That is
                                // observed, not documented.
                                if (message.EndsWith(" ", StringComparison.Ordinal))
                                {
                                    message = message.Substring(0, message.Length - 1);
                                }

                                message = ToValidXmlText(message);

                                // Events that share an Id and Version share a symbol, so make the string ID unique.
                                messageStringId = $"event_{symbolName}";
                                for (int suffix = 2; !emittedStringIds.Add(messageStringId); suffix++)
                                {
                                    messageStringId = $"event_{symbolName}_{suffix}";
                                }
                                eventLocalizations.Add(new KeyValuePair<string, string>(messageStringId, message));
                            }

                            // Render event element using XmlWriter
                            var eventSb = new StringBuilder();
                            using (var ew = XmlWriter.Create(eventSb, fragmentSettings))
                            {
                                ew.WriteStartElement("event");
                                ew.WriteAttributeString("value", eventInfo->EventDescriptor.Id.ToString());
                                ew.WriteAttributeString("symbol", symbolName);
                                ew.WriteAttributeString("version", eventInfo->EventDescriptor.Version.ToString());
                                ew.WriteAttributeString("task", taskName);
                                
                                if (channel != null)
                                {
                                    ew.WriteAttributeString("channel", channel.Id);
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
                                
                                if (messageStringId != null)
                                {
                                    ew.WriteAttributeString("message", $"$(string.{messageStringId})");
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
                
                writer.WriteStartElement("events");
                
                writer.WriteStartElement("provider");
                writer.WriteAttributeString("name", providerName);
                writer.WriteAttributeString("guid", "{" + providerGuid.ToString() + "}");
                writer.WriteAttributeString("resourceFileName", providerName);
                writer.WriteAttributeString("messageFileName", providerName);
                writer.WriteAttributeString("symbol", Regex.Replace(providerName, @"[^\w]", ""));
                writer.WriteAttributeString("source", "Xml");

                // Collect localized strings
                List<KeyValuePair<string, string>> localizedStrings = new List<KeyValuePair<string, string>>();

                // Channels
                if (channels != null && channels.Count > 0)
                {
                    writer.WriteStartElement("channels");
                    foreach (var keyValue in channels)
                    {
                        var channel = keyValue.Value;
                        if (channel.Imported)
                        {
                            writer.WriteStartElement("importChannel");
                            writer.WriteAttributeString("chid", channel.Id);
                            writer.WriteAttributeString("name", channel.Path);
                        }
                        else
                        {
                            writer.WriteStartElement("channel");
                            writer.WriteAttributeString("chid", channel.Id);
                            writer.WriteAttributeString("name", channel.Path);
                            writer.WriteAttributeString("type", channel.Type);
                            writer.WriteAttributeString("value", keyValue.Key.ToString());
                        }
                        writer.WriteEndElement();
                    }
                    writer.WriteEndElement(); // channels
                }

                // Keywords
                if (keywords != null && keywords.Count > 0)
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
                            localizedStrings.Add(new KeyValuePair<string, string>(stringId, keyValue.Value));
                        }
                    }
                    writer.WriteEndElement(); // keywords
                }

                // Tasks
                writer.WriteStartElement("tasks");
                foreach (var taskValue in tasks.Keys)
                {
                    var task = tasks[taskValue];
                    string taskStringId = $"task_{task.Name}";
                    
                    writer.WriteStartElement("task");
                    writer.WriteAttributeString("name", task.Name);
                    writer.WriteAttributeString("message", $"$(string.{taskStringId})");
                    writer.WriteAttributeString("value", taskValue.ToString());
                    
                    if (emittedStringIds.Add(taskStringId))
                    {
                        localizedStrings.Add(new KeyValuePair<string, string>(taskStringId, task.Name));
                    }
                    
                    if (task.Opcodes != null)
                    {
                        writer.WriteStartElement("opcodes");
                        foreach (var keyValue in task.Opcodes)
                        {
                            string opcodeStringId = $"opcode_{task.Name}{keyValue.Value}";
                            writer.WriteStartElement("opcode");
                            writer.WriteAttributeString("name", keyValue.Value);
                            writer.WriteAttributeString("message", $"$(string.{opcodeStringId})");
                            writer.WriteAttributeString("value", keyValue.Key.ToString());
                            writer.WriteEndElement();
                            
                            if (emittedStringIds.Add(opcodeStringId))
                            {
                                localizedStrings.Add(new KeyValuePair<string, string>(opcodeStringId, keyValue.Value));
                            }
                        }
                        writer.WriteEndElement(); // opcodes
                    }
                    
                    writer.WriteEndElement(); // task
                }
                writer.WriteEndElement(); // tasks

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
                localizedStrings.AddRange(eventLocalizations);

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
        /// <summary>
        /// Opens the Event Log (wevtapi) metadata of the provider, or returns IntPtr.Zero if the provider is not a
        /// registered Event Log publisher or wevtapi cannot read it. The caller must EvtClose the handle.
        /// </summary>
        private static IntPtr OpenEventLogPublisher(Guid providerGuid)
        {
            try
            {
                // EvtOpenPublisherMetadata takes the publisher name, which is the name TDH lists for the GUID's
                // manifest. TDH can also list the GUID under a MOF name (RmClient_RestartManager for
                // Microsoft-Windows-RestartManager). The provider name in the events' TRACE_EVENT_INFO is not used: for
                // some providers it is not the publisher name.
                // TdhEnumerateProviders failures throw, not return; the manifest is then still written, without the
                // Event Log details.
                string publisherName;
                try
                {
                    publisherName = TraceEventProviders.GetManifestProviderName(providerGuid);
                }
                catch (Exception)
                {
                    publisherName = null;
                }

                IntPtr publisherMetadata = OpenEventLogPublisher(publisherName, providerGuid);
                if (publisherMetadata != IntPtr.Zero)
                {
                    return publisherMetadata;
                }

                // The name was looked up when this process first enumerated the providers, so the provider may have
                // been registered, or registered under another name, since. Nothing is cached, so each such call
                // enumerates every provider again.
                string currentName;
                try
                {
                    currentName = TraceEventProviders.GetCurrentManifestProviderName(providerGuid);
                }
                catch (Exception)
                {
                    return IntPtr.Zero;
                }

                if (string.Equals(currentName, publisherName, StringComparison.OrdinalIgnoreCase))
                {
                    return IntPtr.Zero;
                }

                return OpenEventLogPublisher(currentName, providerGuid);
            }
            catch (DllNotFoundException)
            {
                return IntPtr.Zero;
            }
            catch (EntryPointNotFoundException)
            {
                return IntPtr.Zero;
            }
        }

        // Opens the Event Log publisher 'publisherName' if its GUID is 'providerGuid', or returns IntPtr.Zero.
        private static IntPtr OpenEventLogPublisher(string publisherName, Guid providerGuid)
        {
            if (publisherName == null)
            {
                return IntPtr.Zero;
            }

            IntPtr publisherMetadata = EvtOpenPublisherMetadata(IntPtr.Zero, publisherName, null, 0, 0);
            if (publisherMetadata != IntPtr.Zero && GetPublisherGuid(publisherMetadata) != providerGuid)
            {
                // The publisher is another provider's, or its GUID cannot be read.
                EvtClose(publisherMetadata);
                return IntPtr.Zero;
            }

            return publisherMetadata;
        }

        // The GUID of a publisher metadata handle, or Guid.Empty if it cannot be read.
        private static Guid GetPublisherGuid(IntPtr publisherMetadata)
        {
            const int BufferSize = EvtVariantSize + 16;
            byte* buffer = stackalloc byte[BufferSize];
            int used;
            if (!EvtGetPublisherMetadataProperty(publisherMetadata, PublisherMetadataPublisherGuid, 0, BufferSize, buffer, out used) ||
                GetVariantType(buffer, used) != EvtVarTypeGuid)
            {
                return Guid.Empty;
            }

            // The value is a pointer to the GUID, which wevtapi writes after the variant.
            byte* guid = *(byte**)buffer;
            if (guid < buffer + EvtVariantSize || guid > buffer + used - sizeof(Guid))
            {
                return Guid.Empty;
            }

            return *(Guid*)guid;
        }

        // The EVT_VARIANT_TYPE of the EVT_VARIANT at the start of 'buffer', of which wevtapi wrote 'used' bytes, or -1
        // if it did not write a whole EVT_VARIANT.
        private static int GetVariantType(byte* buffer, int used)
        {
            return used >= EvtVariantSize ? *(int*)(buffer + EvtVariantTypeOffset) : -1;
        }

        // The EvtVarTypeString value of the EVT_VARIANT at the start of 'buffer', of which wevtapi wrote 'used' bytes,
        // or null if it is not a string, or not a non-empty null-terminated string within those bytes.
        private static string ReadVariantString(byte* buffer, int used)
        {
            if (GetVariantType(buffer, used) != EvtVarTypeString)
            {
                return null;
            }

            // The value is a pointer to the string, which wevtapi writes after the variant.
            byte* start = *(byte**)buffer;
            byte* end = buffer + used;
            if (start < buffer + EvtVariantSize || start >= end)
            {
                return null;
            }

            char* chars = (char*)start;
            long maxLength = (end - start) / sizeof(char);
            for (int length = 0; length < maxLength; length++)
            {
                if (chars[length] == '\0')
                {
                    return length == 0 ? null : new string(chars, 0, length);
                }
            }

            return null;
        }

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
        /// keyed by descriptor; the infos point into 'buffer' and are valid until the next call. If the call fails,
        /// or tdh.dll on this OS does not export it, 'eventInfos' is left empty and the caller falls back to
        /// TdhGetManifestEventInformation. 'dataSize' is the number of bytes TDH wrote to 'buffer' (0 if it failed).
        /// </summary>
        private static void GetAllEventsInformation(Guid providerGuid, byte version, ref byte* buffer, ref int bufferSize, Dictionary<EVENT_DESCRIPTOR, IntPtr> eventInfos, out int dataSize)
        {
            eventInfos.Clear();
            dataSize = 0;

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
                return;
            }

            if (status != 0)
            {
                return;
            }

            dataSize = Math.Min(size, bufferSize);

            // The buffer starts with 'count' TRACE_EVENT_INFO pointers into itself.
            var versionEventInfos = (TRACE_EVENT_INFO**)buffer;
            for (int i = 0; i < count; i++)
            {
                eventInfos[versionEventInfos[i]->EventDescriptor] = (IntPtr)versionEventInfos[i];
            }
        }

        /// <summary>
        /// Returns 's' with each character that XML 1.0 does not allow (such as U+000B, a lone surrogate or U+FFFE)
        /// replaced by U+FFFD. XmlWriter throws on them, and XML has no way to escape them.
        /// </summary>
        internal static string ToValidXmlText(string s)
        {
            StringBuilder sb = null;
            for (int i = 0; i < s.Length; i++)
            {
                if (XmlConvert.IsXmlChar(s[i]))
                {
                    sb?.Append(s[i]);
                }
                else if (i + 1 < s.Length && XmlConvert.IsXmlSurrogatePair(s[i + 1], s[i]))
                {
                    sb?.Append(s, i, 2);
                    i++;
                }
                else
                {
                    if (sb == null)
                    {
                        sb = new StringBuilder(s.Length);
                        sb.Append(s, 0, i);
                    }
                    sb.Append('\uFFFD');
                }
            }

            return sb?.ToString() ?? s;
        }

        /// <summary>
        /// The Event Log channels that the provider's manifest declares or imports, keyed by the channel value in its
        /// event descriptors, or null if the provider is not a registered Event Log publisher or wevtapi cannot read it.
        /// </summary>
        /// <remarks>
        /// TDH reports a channel's name from the provider's binary, not its type or whether it is imported, which a
        /// manifest needs to declare it. The channels are read from the publisher's Event Log registration instead,
        /// which is what the Event Log routes events by, and which can differ from the binary.
        /// </remarks>
        private static SortedDictionary<byte, ChannelInfo> GetEventLogChannels(Guid providerGuid)
        {
            IntPtr publisherMetadata = OpenEventLogPublisher(providerGuid);
            if (publisherMetadata == IntPtr.Zero)
            {
                return null;
            }

            IntPtr channelReferences = IntPtr.Zero;
            try
            {
                // Big enough for an EVT_VARIANT followed by the longest channel path (255 characters).
                const int VariantBufferSize = 1024;
                byte* variant = stackalloc byte[VariantBufferSize];
                int used;
                if (!EvtGetPublisherMetadataProperty(publisherMetadata, PublisherMetadataChannelReferences, 0, VariantBufferSize, variant, out used) ||
                    GetVariantType(variant, used) != EvtVarTypeEvtHandle)
                {
                    return null;
                }

                channelReferences = *(IntPtr*)variant;
                int count;
                if (!EvtGetObjectArraySize(channelReferences, out count))
                {
                    return null;
                }

                var channels = new SortedDictionary<byte, ChannelInfo>();
                var channelIds = new HashSet<string>();
                for (int i = 0; i < count; i++)
                {
                    uint value, flags;
                    string path = null;
                    if (!EvtGetObjectArrayProperty(channelReferences, PublisherMetadataChannelReferencePath, i, 0, VariantBufferSize, variant, out used) ||
                        (path = ReadVariantString(variant, used)) == null ||
                        !TryGetChannelReferenceUInt32(channelReferences, PublisherMetadataChannelReferenceID, i, out value) ||
                        !TryGetChannelReferenceUInt32(channelReferences, PublisherMetadataChannelReferenceFlags, i, out flags))
                    {
                        continue;
                    }

                    // An event descriptor's channel is a byte, so no event can refer to a larger value. The manifest
                    // compiler gives each channel its own value; keep the first if a registration does not.
                    if (value > byte.MaxValue || channels.ContainsKey((byte)value))
                    {
                        continue;
                    }

                    var channel = new ChannelInfo();
                    channel.Path = ToValidXmlText(path);
                    if ((flags & EvtChannelReferenceImported) == 0)
                    {
                        // A declared channel must have a type.
                        channel.Type = GetChannelType(path);
                        if (channel.Type == null)
                        {
                            continue;
                        }
                    }

                    // Paths that differ only in non-word characters would share an id, so make it unique.
                    string id = Regex.Replace(channel.Path, @"[^\w]", "_");
                    channel.Id = id;
                    for (int suffix = 2; !channelIds.Add(channel.Id); suffix++)
                    {
                        channel.Id = id + "_" + suffix;
                    }

                    channels[(byte)value] = channel;
                }

                return channels;
            }
            finally
            {
                if (channelReferences != IntPtr.Zero)
                {
                    EvtClose(channelReferences);
                }
                EvtClose(publisherMetadata);
            }
        }

        // Reads an EvtVarTypeUInt32 property of the 'index'th channel reference.
        private static bool TryGetChannelReferenceUInt32(IntPtr channelReferences, int propertyId, int index, out uint value)
        {
            byte* variant = stackalloc byte[EvtVariantSize];
            int used;
            value = 0;
            if (!EvtGetObjectArrayProperty(channelReferences, propertyId, index, 0, EvtVariantSize, variant, out used) ||
                GetVariantType(variant, used) != EvtVarTypeUInt32)
            {
                return false;
            }

            value = *(uint*)variant;
            return true;
        }

        // The manifest name of a channel's type (EVT_CHANNEL_TYPE), or null if wevtapi cannot read its configuration.
        private static string GetChannelType(string channelPath)
        {
            IntPtr channelConfig = EvtOpenChannelConfig(IntPtr.Zero, channelPath, 0);
            if (channelConfig == IntPtr.Zero)
            {
                return null;
            }

            try
            {
                byte* variant = stackalloc byte[EvtVariantSize];
                int used;
                if (!EvtGetChannelConfigProperty(channelConfig, ChannelConfigType, 0, EvtVariantSize, variant, out used) ||
                    GetVariantType(variant, used) != EvtVarTypeUInt32)
                {
                    return null;
                }

                switch (*(uint*)variant)
                {
                    case 0: return "Admin";
                    case 1: return "Operational";
                    case 2: return "Analytic";
                    case 3: return "Debug";
                    default: return null;
                }
            }
            finally
            {
                EvtClose(channelConfig);
            }
        }

        /// <summary>
        /// An Event Log channel that a provider writes to, as the Event Log API (wevtapi) reports it.
        /// </summary>
        private class ChannelInfo
        {
            // The chid that events use to refer to the channel.
            public string Id;
            // e.g. Microsoft-Windows-TaskScheduler/Operational, or System for an imported channel.
            public string Path;
            // Admin, Operational, Analytic or Debug; null for an imported channel.
            public string Type;
            // An imported channel (such as System) is declared by another manifest.
            public bool Imported { get { return Type == null; } }
        }

        private static string MakeLegalIdentifier(string name)
        {
            // TODO FIX NOW beef this up.
            name = name.Replace(" ", "");
            name = name.Replace("-", "_");
            return name;
        }

        /// <summary>
        /// Generates a space separated list of set of keywords 'keywordSet' using the table 'keywords'
        /// It will generate new keyword names if needed and add them to 'keywords' if they are not present.  
        /// </summary>
        private static string GetKeywordStr(SortedDictionary<ulong, string> keywords, ulong keywordSet)
        {
            var ret = "";
            // TODO FIX NOW  what should we be doing here?   I do want pass along channel information
            // We skip the reserved keywords (48 and above)
            for (int i = 0; i < 48; i++)
            {
                ulong keyword = 1UL << i;
                if ((keyword & keywordSet) != 0)
                {
                    string keywordStr;
                    if (!keywords.TryGetValue(keyword, out keywordStr))
                    {
                        keywordStr = "keyword_" + keyword.ToString("x");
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
            public SortedDictionary<int, string> Opcodes;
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
                if (!ValidateEventInfo())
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
            private bool ValidateEventInfo()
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
            private static bool ValidateRange(int bufferLength, int offset, long size)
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

        // EVT_PUBLISHER_METADATA_PROPERTY_ID (winevt.h)
        private const int PublisherMetadataPublisherGuid = 0;
        private const int PublisherMetadataChannelReferences = 6;
        private const int PublisherMetadataChannelReferencePath = 7;
        private const int PublisherMetadataChannelReferenceID = 9;
        private const int PublisherMetadataChannelReferenceFlags = 10;

        // EVT_CHANNEL_REFERENCE_FLAGS (winevt.h)
        private const uint EvtChannelReferenceImported = 1;

        // EVT_CHANNEL_CONFIG_PROPERTY_ID (winevt.h)
        private const int ChannelConfigType = 2;

        // EVT_VARIANT (winevt.h): an 8-byte value (or a pointer to it), then DWORD Count, then DWORD Type.
        private const int EvtVariantSize = 16;
        private const int EvtVariantTypeOffset = 12;

        // EVT_VARIANT_TYPE (winevt.h)
        private const int EvtVarTypeString = 1;
        private const int EvtVarTypeUInt32 = 8;
        private const int EvtVarTypeGuid = 15;
        private const int EvtVarTypeEvtHandle = 32;

        [DllImport("wevtapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr EvtOpenPublisherMetadata(IntPtr session, string publisherId, string logFilePath, int locale, int flags);

        [DllImport("wevtapi.dll", SetLastError = true)]
        private static extern bool EvtGetPublisherMetadataProperty(IntPtr publisherMetadata, int propertyId, int flags, int bufferSize, byte* buffer, out int bufferUsed);

        [DllImport("wevtapi.dll", SetLastError = true)]
        private static extern bool EvtGetObjectArraySize(IntPtr objectArray, out int objectArraySize);

        [DllImport("wevtapi.dll", SetLastError = true)]
        private static extern bool EvtGetObjectArrayProperty(IntPtr objectArray, int propertyId, int arrayIndex, int flags, int bufferSize, byte* buffer, out int bufferUsed);

        [DllImport("wevtapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr EvtOpenChannelConfig(IntPtr session, string channelPath, int flags);

        [DllImport("wevtapi.dll", SetLastError = true)]
        private static extern bool EvtGetChannelConfigProperty(IntPtr channelConfig, int propertyId, int flags, int bufferSize, byte* buffer, out int bufferUsed);

        [DllImport("wevtapi.dll")]
        private static extern bool EvtClose(IntPtr handle);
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
