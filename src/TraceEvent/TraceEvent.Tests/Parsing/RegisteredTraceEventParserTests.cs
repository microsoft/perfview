using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Session;
using FastSerialization;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using Xunit;
using Xunit.Abstractions;

namespace TraceEventTests
{
    public class RegisteredTraceEventParserTests
    {
        private readonly ITestOutputHelper _output;

        public RegisteredTraceEventParserTests(ITestOutputHelper output)
        {
            _output = output;
        }

        /// <summary>
        /// Test that GetManifestForRegisteredProvider does not produce duplicate string IDs in the stringTable.
        /// </summary>
        [WindowsFact]
        public void GetManifestForRegisteredProvider_NoDuplicateStringTableEntries()
        {
            const string providerName = "Microsoft-JScript";

            string manifest = RegisteredTraceEventParser.GetManifestForRegisteredProvider(providerName);

            Assert.NotNull(manifest);
            Assert.NotEmpty(manifest);

            _output.WriteLine($"Generated manifest for {providerName} (length: {manifest.Length} chars)");

            var stringIdPattern = new Regex(@"<string\s+id=""([^""]+)""", RegexOptions.Compiled);
            var matches = stringIdPattern.Matches(manifest);

            var stringIds = new List<string>();
            foreach (Match match in matches)
            {
                stringIds.Add(match.Groups[1].Value);
            }

            _output.WriteLine($"Found {stringIds.Count} string entries in stringTable");

            var duplicates = stringIds
                .GroupBy(id => id)
                .Where(g => g.Count() > 1)
                .Select(g => new { Id = g.Key, Count = g.Count() })
                .ToList();

            if (duplicates.Any())
            {
                _output.WriteLine($"Found {duplicates.Count} duplicate string IDs:");
                foreach (var dup in duplicates)
                {
                    _output.WriteLine($"  '{dup.Id}' appears {dup.Count} times");
                }
            }

            Assert.Empty(duplicates);
        }

        /// <summary>
        /// Test that GetManifestForRegisteredProvider produces well-formed XML that escapes special characters once.
        /// Microsoft-Windows-Ntfs has map entries named &lt;unknown&gt;.
        /// </summary>
        [WindowsFact]
        public void GetManifestForRegisteredProvider_ProperlyEscapesXmlCharacters()
        {
            const string providerName = "Microsoft-Windows-Ntfs";

            string manifest = RegisteredTraceEventParser.GetManifestForRegisteredProvider(providerName);

            Assert.NotNull(manifest);
            Assert.NotEmpty(manifest);

            _output.WriteLine($"Generated manifest for {providerName} (length: {manifest.Length} chars)");

            var xmlDoc = new XmlDocument();
            try
            {
                xmlDoc.LoadXml(manifest);
                _output.WriteLine("Manifest is well-formed XML");
            }
            catch (XmlException ex)
            {
                _output.WriteLine($"Manifest XML parsing failed: {ex.Message}");
                _output.WriteLine($"Line {ex.LineNumber}, Position {ex.LinePosition}");
                
                var lines = manifest.Split('\n');
                if (ex.LineNumber > 0 && ex.LineNumber <= lines.Length)
                {
                    int start = Math.Max(0, ex.LineNumber - 3);
                    int end = Math.Min(lines.Length, ex.LineNumber + 2);
                    _output.WriteLine("\nContext:");
                    for (int i = start; i < end; i++)
                    {
                        string marker = (i == ex.LineNumber - 1) ? ">>> " : "    ";
                        _output.WriteLine($"{marker}{i + 1}: {lines[i]}");
                    }
                }
                
                throw;
            }

            var nsmgr = new XmlNamespaceManager(xmlDoc.NameTable);
            nsmgr.AddNamespace("e", "http://schemas.microsoft.com/win/2004/08/events");
            nsmgr.AddNamespace("win", "http://manifests.microsoft.com/win/2004/08/windows/events");

            var keywords = xmlDoc.SelectNodes("//e:keyword", nsmgr);
            var tasks = xmlDoc.SelectNodes("//e:task", nsmgr);
            var opcodes = xmlDoc.SelectNodes("//e:opcode", nsmgr);
            var valueMaps = xmlDoc.SelectNodes("//e:valueMap", nsmgr);
            var bitMaps = xmlDoc.SelectNodes("//e:bitMap", nsmgr);
            var stringElements = xmlDoc.SelectNodes("//e:string", nsmgr);

            _output.WriteLine($"Found {keywords?.Count ?? 0} keywords");
            _output.WriteLine($"Found {tasks?.Count ?? 0} tasks");
            _output.WriteLine($"Found {opcodes?.Count ?? 0} opcodes");
            _output.WriteLine($"Found {valueMaps?.Count ?? 0} valueMaps");
            _output.WriteLine($"Found {bitMaps?.Count ?? 0} bitMaps");
            _output.WriteLine($"Found {stringElements?.Count ?? 0} string entries");

            Assert.Contains(stringElements.Cast<XmlElement>(), element => element.GetAttribute("value") == "<unknown>");
            Assert.Contains("value=\"&lt;unknown&gt;\"", manifest);
        }

        /// <summary>
        /// Test that the manifest output does not contain double-escaped XML entities.
        /// </summary>
        [WindowsFact]
        public void GetManifestForRegisteredProvider_NoDoubleEscapedEntities()
        {
            const string providerName = "Microsoft-Windows-DotNETRuntime";

            string manifest = RegisteredTraceEventParser.GetManifestForRegisteredProvider(providerName);

            Assert.NotNull(manifest);
            Assert.NotEmpty(manifest);

            // Double-escaping patterns that would indicate XmlEscape + XmlWriter double-escaping
            string[] doubleEscapePatterns = new[]
            {
                "&amp;amp;",
                "&amp;lt;",
                "&amp;gt;",
                "&amp;quot;",
                "&amp;apos;"
            };

            foreach (var pattern in doubleEscapePatterns)
            {
                Assert.DoesNotContain(pattern, manifest);
            }

            var xmlDoc = new XmlDocument();
            xmlDoc.LoadXml(manifest);
            var nsmgr = new XmlNamespaceManager(xmlDoc.NameTable);
            nsmgr.AddNamespace("e", "http://schemas.microsoft.com/win/2004/08/events");
            Assert.NotEmpty(xmlDoc.SelectNodes("//e:string", nsmgr).Cast<XmlNode>());
        }

        /// <summary>
        /// Test that a map is written however the map lookups are ordered. DotNETRuntime's GCSuspendEEReasonMap was
        /// dropped because an earlier, smaller map left too small a buffer size for it.
        /// </summary>
        [WindowsFact]
        public void GetManifestForRegisteredProvider_WritesMapsLargerThanEarlierOnes()
        {
            string manifest = RegisteredTraceEventParser.GetManifestForRegisteredProvider("Microsoft-Windows-DotNETRuntime");

            var xmlDoc = new XmlDocument();
            xmlDoc.LoadXml(manifest);
            var nsmgr = new XmlNamespaceManager(xmlDoc.NameTable);
            nsmgr.AddNamespace("e", "http://schemas.microsoft.com/win/2004/08/events");

            Assert.NotNull(xmlDoc.SelectSingleNode("//e:valueMap[@name='GCSuspendEEReasonMap']", nsmgr));

            // GCSuspendEEBegin (event 9) has a Reason field that uses the map.
            var eventNode = (XmlElement)xmlDoc.SelectSingleNode("//e:event[@value='9']", nsmgr);
            Assert.NotNull(eventNode);
            var reason = (XmlElement)xmlDoc.SelectSingleNode($"//e:template[@tid='{eventNode.GetAttribute("template")}']/e:data[@name='Reason']", nsmgr);
            Assert.NotNull(reason);
            Assert.Equal("GCSuspendEEReasonMap", reason.GetAttribute("map"));
        }

        /// <summary>
        /// Test that the Event Log channels are declared and that each event refers to its own channel.
        /// Microsoft-Windows-TaskScheduler imports System, declares Microsoft-Windows-TaskScheduler/Operational
        /// (value 16), and logs event 100 to Operational. The declared and imported channels' paths and values are
        /// compared with the channel references the Event Log API (wevtapi) reports for the publisher, and each
        /// event's channel with the channel wevtapi gives the same Id and Version. Without
        /// ManifestGenerationOptions.IncludeChannels, the manifest has no channels.
        /// </summary>
        [WindowsFact]
        public void GetManifestForRegisteredProvider_IncludesEventLogChannels()
        {
            const string providerName = "Microsoft-Windows-TaskScheduler";
            const string operationalChid = "Microsoft_Windows_TaskScheduler_Operational";

            var withoutChannels = new XmlDocument();
            withoutChannels.LoadXml(RegisteredTraceEventParser.GetManifestForRegisteredProvider(providerName));
            var withoutNsmgr = new XmlNamespaceManager(withoutChannels.NameTable);
            withoutNsmgr.AddNamespace("e", "http://schemas.microsoft.com/win/2004/08/events");
            Assert.Null(withoutChannels.SelectSingleNode("//e:channels", withoutNsmgr));
            Assert.Null(withoutChannels.SelectSingleNode("//e:events/e:event[@channel]", withoutNsmgr));

            string manifest = RegisteredTraceEventParser.GetManifestForRegisteredProvider(providerName, ManifestGenerationOptions.IncludeChannels);

            var doc = new XmlDocument();
            doc.LoadXml(manifest);
            var nsmgr = new XmlNamespaceManager(doc.NameTable);
            nsmgr.AddNamespace("e", "http://schemas.microsoft.com/win/2004/08/events");

            // Every attribute of the two channels TaskScheduler has always had.
            var system = (XmlElement)doc.SelectSingleNode("//e:channels/e:importChannel[@name='System']", nsmgr);
            Assert.NotNull(system);
            Assert.Equal("chid=System name=System", Attributes(system));
            var operational = (XmlElement)doc.SelectSingleNode("//e:channels/e:channel[@name='Microsoft-Windows-TaskScheduler/Operational']", nsmgr);
            Assert.NotNull(operational);
            Assert.Equal($"chid={operationalChid} name=Microsoft-Windows-TaskScheduler/Operational type=Operational value=16", Attributes(operational));

            var event100 = (XmlElement)doc.SelectSingleNode("//e:events/e:event[@value='100'][@version='0']", nsmgr);
            Assert.NotNull(event100);
            Assert.True(event100.HasAttribute("channel"), "Expected event 100 to have a channel");
            Assert.Equal(operationalChid, event100.GetAttribute("channel"));

            // The channels and their values must be exactly those the publisher's Event Log registration references.
            // chid -> channel value; an imported channel has no value attribute, so its value comes from the registration.
            Dictionary<string, uint> references = GetEventLogChannelReferences(providerName);
            var channelValues = new Dictionary<string, uint>();
            var channelPaths = new List<string>();
            foreach (XmlElement channel in doc.SelectNodes("//e:channels/*", nsmgr))
            {
                _output.WriteLine($"{channel.LocalName} {Attributes(channel)}");
                string path = channel.GetAttribute("name");
                Assert.True(references.ContainsKey(path), $"{path} is not one of the publisher's channels");
                if (channel.LocalName == "channel")
                {
                    Assert.Equal(references[path].ToString(), channel.GetAttribute("value"));
                }
                channelPaths.Add(path);
                channelValues.Add(channel.GetAttribute("chid"), references[path]);
            }
            Assert.Equal(references.Keys.OrderBy(p => p, StringComparer.Ordinal), channelPaths.OrderBy(p => p, StringComparer.Ordinal));

            // Event "Id/Version" -> channel value, 0 for an event without a channel.
            var manifestChannels = new Dictionary<string, uint>();
            foreach (XmlElement evt in doc.SelectNodes("//e:events/e:event", nsmgr))
            {
                uint value = evt.HasAttribute("channel") ? channelValues[evt.GetAttribute("channel")] : 0;
                string key = evt.GetAttribute("value") + "/" + evt.GetAttribute("version");
                Assert.False(manifestChannels.ContainsKey(key), $"Two manifest events are {key}; the test keys events by Id/Version");
                manifestChannels.Add(key, value);
            }

            Dictionary<string, EventLogEvent> eventLogEvents = GetEventLogEvents(providerName, includeChannels: true, includeMessages: false);
            _output.WriteLine($"{providerName}: {manifestChannels.Count} events in the manifest, {eventLogEvents.Count} in the Event Log API, " +
                $"{manifestChannels.Values.Count(v => v != 0)} with a channel");
            Assert.Equal(
                eventLogEvents.OrderBy(e => e.Key).Select(e => e.Key + "=" + e.Value.Channel),
                manifestChannels.OrderBy(e => e.Key).Select(e => e.Key + "=" + e.Value));
        }

        /// <summary>
        /// Test that a provider still gets its channels when the provider list, which is enumerated once per process,
        /// is stale. Microsoft-Windows-TaskScheduler's entry is replaced as it would be had its manifest been
        /// registered later (no entry), or re-registered under another name (another publisher's name, or a name no
        /// publisher has). The list itself is left unchanged.
        /// </summary>
        [WindowsFact]
        public void GetManifestForRegisteredProvider_IncludesChannelsWhenProviderListIsStale()
        {
            var providerGuid = new Guid("de7b24ea-73c8-4a09-985d-5bdadcfa9017");    // Microsoft-Windows-TaskScheduler
            var field = typeof(TraceEventSession).GetField("s_manifestProviderNames",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            Assert.NotNull(field);
            var current = TraceEventSession.ManifestProviderNames;
            Assert.Equal("Microsoft-Windows-TaskScheduler", current[providerGuid]);

            try
            {
                foreach (string staleName in new[] { null, "Microsoft-Windows-RestartManager", "Microsoft-Windows-TaskScheduler-Unregistered" })
                {
                    var stale = new Dictionary<Guid, string>(current);
                    stale.Remove(providerGuid);
                    if (staleName != null)
                    {
                        stale[providerGuid] = staleName;
                    }
                    field.SetValue(null, stale);

                    string manifest = RegisteredTraceEventParser.GetManifestForRegisteredProvider(providerGuid, ManifestGenerationOptions.IncludeChannels);

                    Assert.True(manifest.Contains("name=\"Microsoft-Windows-TaskScheduler/Operational\""), $"No channels with the cached name {staleName ?? "missing"}");
                    Assert.Equal(staleName, TraceEventProviders.GetManifestProviderName(providerGuid));
                }
            }
            finally
            {
                field.SetValue(null, current);
            }
        }

        /// <summary>
        /// Test that the Event Log publisher is found by the provider's manifest name. TDH also lists
        /// Microsoft-Windows-RestartManager's GUID as the MOF provider RmClient_RestartManager, which
        /// EvtOpenPublisherMetadata cannot open, so using that name would silently lose its channels.
        /// </summary>
        [WindowsFact]
        public void GetManifestForRegisteredProvider_FindsPublisherByManifestName()
        {
            var providerGuid = new Guid("0888e5ef-9b98-4695-979d-e92ce4247224");

            Assert.Equal("Microsoft-Windows-RestartManager", TraceEventProviders.GetManifestProviderName(providerGuid));
            _output.WriteLine($"GetProviderName: {TraceEventProviders.GetProviderName(providerGuid)}");

            string manifest = RegisteredTraceEventParser.GetManifestForRegisteredProvider(providerGuid, ManifestGenerationOptions.IncludeChannels);

            var doc = new XmlDocument();
            doc.LoadXml(manifest);
            var nsmgr = new XmlNamespaceManager(doc.NameTable);
            nsmgr.AddNamespace("e", "http://schemas.microsoft.com/win/2004/08/events");

            var operational = (XmlElement)doc.SelectSingleNode("//e:channels/e:channel[@name='Microsoft-Windows-RestartManager/Operational']", nsmgr);
            Assert.NotNull(operational);
            Assert.Equal("chid=Microsoft_Windows_RestartManager_Operational name=Microsoft-Windows-RestartManager/Operational type=Operational value=16", Attributes(operational));
        }

        /// <summary>
        /// Test that each event gets exactly its own message. The manifest's messages (read through TDH) are compared
        /// with those the Event Log API (wevtapi) formats for the same Id and Version, which also checks that TDH's
        /// trailing space is removed and that no event gains or loses a message. Both read the same localized
        /// resources, so the test is culture neutral. Microsoft-Windows-TaskScheduler is used because none of its
        /// messages has a %n!S! insertion, the first of which EvtFormatMessage rewrites to %n.
        /// </summary>
        [WindowsFact]
        public void GetManifestForRegisteredProvider_IncludesEventMessages()
        {
            const string providerName = "Microsoft-Windows-TaskScheduler";

            string manifest = RegisteredTraceEventParser.GetManifestForRegisteredProvider(providerName);

            var doc = new XmlDocument();
            doc.LoadXml(manifest);
            var nsmgr = new XmlNamespaceManager(doc.NameTable);
            nsmgr.AddNamespace("e", "http://schemas.microsoft.com/win/2004/08/events");

            var strings = new Dictionary<string, string>();
            foreach (XmlElement str in doc.SelectNodes("//e:stringTable/e:string", nsmgr))
            {
                strings.Add(str.GetAttribute("id"), str.GetAttribute("value"));
            }

            // Event "Id/Version" -> message
            var manifestMessages = new Dictionary<string, string>();
            foreach (XmlElement evt in doc.SelectNodes("//e:events/e:event[@message]", nsmgr))
            {
                var match = Regex.Match(evt.GetAttribute("message"), @"^\$\(string\.(.*)\)$");
                Assert.True(match.Success, "Unexpected message reference " + evt.GetAttribute("message"));
                Assert.True(strings.ContainsKey(match.Groups[1].Value), "Missing string " + match.Groups[1].Value);
                string key = evt.GetAttribute("value") + "/" + evt.GetAttribute("version");
                Assert.False(manifestMessages.ContainsKey(key), $"Two manifest events are {key}; the test keys events by Id/Version");
                manifestMessages.Add(key, strings[match.Groups[1].Value]);
            }

            var eventLogMessages = GetEventLogEvents(providerName, includeChannels: false, includeMessages: true)
                .Where(e => e.Value.Message != null)
                .ToDictionary(e => e.Key, e => e.Value.Message);
            _output.WriteLine($"{providerName}: {manifestMessages.Count} events with messages in the manifest, {eventLogMessages.Count} in the Event Log API");
            Assert.NotEmpty(eventLogMessages);

            Assert.Equal(eventLogMessages.Keys.OrderBy(k => k), manifestMessages.Keys.OrderBy(k => k));
            foreach (var expected in eventLogMessages)
            {
                Assert.Equal(expected.Value, manifestMessages[expected.Key]);
            }
        }

        /// <summary>
        /// Test that ToValidXmlText, which cleans event messages and channel paths, replaces exactly the characters
        /// that XML does not allow with U+FFFD and keeps everything else, including valid surrogate pairs. Its result
        /// must be text that XmlWriter can write as an attribute value, or GetManifestForRegisteredProvider throws for
        /// the whole provider.
        /// </summary>
        [Fact]
        public void ToValidXmlText_ReplacesOnlyCharactersXmlDisallows()
        {
            var cases = new[]
            {
                // Valid text, returned unchanged.
                new { Input = "a <b> & \"c\" 'd'", Expected = "a <b> & \"c\" 'd'" },
                new { Input = "line1\r\nline2\tend", Expected = "line1\r\nline2\tend" },
                new { Input = "a\uD83D\uDE00b", Expected = "a\uD83D\uDE00b" },
                // Characters XML does not allow.
                new { Input = "a\u000Bb", Expected = "a\uFFFDb" },
                new { Input = "a\u0001b", Expected = "a\uFFFDb" },
                new { Input = "a\uFFFEb", Expected = "a\uFFFDb" },
                new { Input = "a\uD800b", Expected = "a\uFFFDb" },
                new { Input = "a\uD800", Expected = "a\uFFFD" },
                new { Input = "a\uDC00b", Expected = "a\uFFFDb" },
                new { Input = "\u000B\u0001", Expected = "\uFFFD\uFFFD" },
                // A valid surrogate pair after a replacement, and before one, survives.
                new { Input = "a\u000B\uD83D\uDE00b", Expected = "a\uFFFD\uD83D\uDE00b" },
                new { Input = "a\uD83D\uDE00\u000Bb", Expected = "a\uD83D\uDE00\uFFFDb" },
            };

            foreach (var c in cases)
            {
                string result = RegisteredTraceEventParser.ToValidXmlText(c.Input);
                _output.WriteLine($"{Hex(c.Input)} -> {Hex(result)}");

                Assert.True(c.Expected == result, $"Expected {Hex(c.Expected)} but got {Hex(result)}");
                Assert.True(IsWritableAsXmlAttribute(result), "XmlWriter rejects " + Hex(result));
                if (c.Expected == c.Input)
                {
                    Assert.Same(c.Input, result);
                }
            }
        }

        /// <summary>
        /// Test that a field's output type is written when it is not the default for its input type, and that reading the
        /// manifest back formats the field by it. Kernel-Network event 10 (TCP data sent over IPv4) holds UInt32 IPv4
        /// addresses and UInt16 ports.
        /// </summary>
        [WindowsFact]
        public void GetManifestForRegisteredProvider_WritesNonDefaultOutTypes()
        {
            string manifest = RegisteredTraceEventParser.GetManifestForRegisteredProvider("Microsoft-Windows-Kernel-Network");

            var xmlDoc = new XmlDocument();
            xmlDoc.LoadXml(manifest);
            var nsmgr = new XmlNamespaceManager(xmlDoc.NameTable);
            nsmgr.AddNamespace("e", "http://schemas.microsoft.com/win/2004/08/events");

            var eventNode = (XmlElement)xmlDoc.SelectSingleNode("//e:event[@value='10'][@version='0']", nsmgr);
            Assert.NotNull(eventNode);
            string templateId = eventNode.GetAttribute("template");
            var outTypes = new Dictionary<string, string>();
            foreach (XmlElement data in xmlDoc.SelectNodes($"//e:template[@tid='{templateId}']/e:data", nsmgr))
            {
                outTypes[data.GetAttribute("name")] = data.GetAttribute("outType");
            }

            Assert.Equal("win:IPv4", outTypes["daddr"]);
            Assert.Equal("win:IPv4", outTypes["saddr"]);
            Assert.Equal("win:Port", outTypes["dport"]);
            Assert.Equal("win:Port", outTypes["sport"]);
            Assert.Equal("", outTypes["PID"]);        // UInt32 with the default output type.

            DynamicTraceEventData template = null;
            var providerManifest = new ProviderManifest(new MemoryStream(Encoding.UTF8.GetBytes(manifest)));
            providerManifest.ParseProviderEvents(t =>
            {
                if ((int)t.ID == 10)
                {
                    template = t;
                }
                return EventFilterResponse.AcceptEvent;
            }, false);

            Assert.NotNull(template);
            Assert.Equal(TdhFormatter.FormatHint.IPv4, template.payloadFetches[Array.IndexOf(template.payloadNames, "daddr")].FormatHint);
            Assert.Equal(TdhFormatter.FormatHint.Port, template.payloadFetches[Array.IndexOf(template.payloadNames, "dport")].FormatHint);
        }

        /// <summary>
        /// Test that events sharing an Id and Version keep their own fields. Kerberos event 13 is two Event Log
        /// message ids, 0x0000000D and 0x8000000D, that differ only in the severity bits.
        /// </summary>
        [WindowsFact]
        public void GetManifestForRegisteredProvider_EventsSharingIdAndVersionKeepTheirOwnFields()
        {
            const string providerName = "Microsoft-Windows-Security-Kerberos";

            string manifest = RegisteredTraceEventParser.GetManifestForRegisteredProvider(providerName);

            Assert.NotNull(manifest);
            Assert.NotEmpty(manifest);

            _output.WriteLine($"Generated manifest for {providerName} (length: {manifest.Length} chars)");

            var xmlDoc = new XmlDocument();
            xmlDoc.LoadXml(manifest);

            var nsmgr = new XmlNamespaceManager(xmlDoc.NameTable);
            nsmgr.AddNamespace("e", "http://schemas.microsoft.com/win/2004/08/events");

            // Template id -> its field names
            var templateFields = new Dictionary<string, string>();
            foreach (XmlNode template in xmlDoc.SelectNodes("//e:template", nsmgr))
            {
                var fieldNames = new List<string>();
                foreach (XmlNode data in template.SelectNodes("e:data", nsmgr))
                {
                    fieldNames.Add(data.Attributes?["name"]?.Value);
                }
                templateFields[template.Attributes?["tid"]?.Value] = string.Join(", ", fieldNames);
            }

            var eventFields = new List<string>();
            foreach (XmlNode eventNode in xmlDoc.SelectNodes("//e:event[@value='13'][@version='0']", nsmgr))
            {
                string templateId = eventNode.Attributes?["template"]?.Value;
                string fields = templateId != null ? templateFields[templateId] : string.Empty;
                _output.WriteLine($"Event 13 opcode={eventNode.Attributes?["opcode"]?.Value ?? "(none)"}: {fields}");
                eventFields.Add(fields);
            }

            Assert.Equal(2, eventFields.Count);
            Assert.Contains("Error, __binLength, binary", eventFields);
            Assert.Contains("Username, __binLength, binary", eventFields);
        }

        [Fact]
        public unsafe void EmbeddedTdhMetadataParser_ToleratesOutOfRangeTopLevelStringOffset()
        {
            byte[] buffer = CreateSinglePropertyEventInfoBuffer();
            fixed (byte* eventInfoBuffer = buffer)
            {
                var eventInfo = (RegisteredTraceEventParser.TRACE_EVENT_INFO*)eventInfoBuffer;
                eventInfo->ProviderNameOffset = buffer.Length + 2;

                DynamicTraceEventData template = new RegisteredTraceEventParser.TdhEventParser(eventInfoBuffer, buffer.Length, null, null).ParseEventMetaData();

                // An out-of-range descriptive string offset is tolerated: the event still parses and the
                // unreadable provider name falls back to its default rather than rejecting the event.
                Assert.NotNull(template);
                Assert.Equal("UnknownProvider", template.ProviderName);
            }
        }

        [Fact]
        public unsafe void EmbeddedTdhMetadataParser_DecodesUInt32AsUnsigned()
        {
            // Regression test for https://github.com/microsoft/perfview/issues/2493
            byte[] buffer = CreateSinglePropertyEventInfoBuffer();
            fixed (byte* eventInfoBuffer = buffer)
            {
                DynamicTraceEventData template = new RegisteredTraceEventParser.TdhEventParser(eventInfoBuffer, buffer.Length, null, null).ParseEventMetaData();

                Assert.NotNull(template);
                Assert.Equal(typeof(uint), template.payloadFetches[0].Type);
            }
        }

        [Fact]
        public unsafe void EmbeddedTdhMetadataParser_ValidatesPropertyArrayBounds()
        {
            byte[] buffer = CreateSinglePropertyEventInfoBuffer();
            fixed (byte* eventInfoBuffer = buffer)
            {
                var eventInfo = (RegisteredTraceEventParser.TRACE_EVENT_INFO*)eventInfoBuffer;
                eventInfo->PropertyCount = 2;
                eventInfo->TopLevelPropertyCount = 2;

                var parser = new RegisteredTraceEventParser.TdhEventParser(eventInfoBuffer, EventInfoPropertyArrayOffset + EventPropertyInfoSize, null, null);

                Assert.Null(parser.ParseEventMetaData());
            }
        }

        [Fact]
        public unsafe void EmbeddedTdhMetadataParser_ToleratesOutOfRangePropertyNameOffset()
        {
            byte[] buffer = CreateSinglePropertyEventInfoBuffer();
            fixed (byte* eventInfoBuffer = buffer)
            {
                var eventInfo = (RegisteredTraceEventParser.TRACE_EVENT_INFO*)eventInfoBuffer;
                eventInfo->EventPropertyInfoArray.NameOffset = buffer.Length + 2;

                DynamicTraceEventData template = new RegisteredTraceEventParser.TdhEventParser(eventInfoBuffer, buffer.Length, null, null).ParseEventMetaData();

                // An out-of-range property name offset is tolerated: the field keeps its place in the
                // payload (with an empty name) rather than rejecting the event.
                Assert.NotNull(template);
                Assert.Equal(new[] { "" }, template.PayloadNames);
            }
        }

        [Fact]
        public unsafe void EmbeddedTdhMetadataParser_ValidatesMapOffsets()
        {
            byte[] buffer = CreateMapInfoBuffer();
            fixed (byte* eventMapBuffer = buffer)
            {
                var eventMap = (RegisteredTraceEventParser.EVENT_MAP_INFO*)eventMapBuffer;
                eventMap->MapEntryArray.NameOffset = buffer.Length + 2;

                Assert.Null(RegisteredTraceEventParser.TdhEventParser.ParseMap(eventMap, eventMapBuffer, buffer.Length));
            }
        }

        [Fact]
        public unsafe void EmbeddedTdhMetadataParser_ValidatesStructRecursionDepth()
        {
            byte[] buffer = CreateSinglePropertyEventInfoBuffer();
            fixed (byte* eventInfoBuffer = buffer)
            {
                var eventInfo = (RegisteredTraceEventParser.TRACE_EVENT_INFO*)eventInfoBuffer;
                eventInfo->EventPropertyInfoArray.Flags = RegisteredTraceEventParser.PROPERTY_FLAGS.Struct;
                eventInfo->EventPropertyInfoArray.InType = (RegisteredTraceEventParser.TdhInputType)0;   // StructStartIndex.
                eventInfo->EventPropertyInfoArray.OutType = (RegisteredTraceEventParser.TdhOutputType)1; // NumOfStructMembers.

                var parser = new RegisteredTraceEventParser.TdhEventParser(eventInfoBuffer, buffer.Length, null, null);

                Assert.Null(parser.ParseEventMetaData());
            }
        }

        [Fact]
        public unsafe void EmbeddedTdhMetadataParser_ParsesValidLengthBoundMetadata()
        {
            byte[] buffer = CreateSinglePropertyEventInfoBuffer();
            fixed (byte* eventInfoBuffer = buffer)
            {
                var parser = new RegisteredTraceEventParser.TdhEventParser(eventInfoBuffer, buffer.Length, null, null);

                DynamicTraceEventData template = parser.ParseEventMetaData();

                Assert.NotNull(template);
                Assert.Equal(new[] { "Field" }, template.PayloadNames);
            }
        }

        [Fact]
        public unsafe void EmbeddedTdhMetadataParser_ParsesValidStructProperty()
        {
            // Build a TRACE_EVENT_INFO with two properties: a top-level struct property whose
            // single member is the UInt32 property at index 1.  This exercises the happy-path
            // recursion into ParseFields for nested struct members, and ensures that a non-zero
            // value in the MapNameOffset union slot of the struct property (which actually
            // overlays the struct 'padding' field in the native union) does not cause
            // ValidateEventInfo to falsely reject the event.
            byte[] buffer = CreateStructPropertyEventInfoBuffer();
            fixed (byte* eventInfoBuffer = buffer)
            {
                DynamicTraceEventData template = new RegisteredTraceEventParser.TdhEventParser(
                    eventInfoBuffer, buffer.Length, null, null).ParseEventMetaData();

                Assert.NotNull(template);
                Assert.Equal(new[] { "Outer" }, template.PayloadNames);
            }
        }

        [Fact]
        public unsafe void EmbeddedTdhMetadataParser_CapturesFormatHintFromOutType()
        {
            byte[] buffer = CreateSinglePropertyEventInfoBuffer();
            fixed (byte* eventInfoBuffer = buffer)
            {
                var eventInfo = (RegisteredTraceEventParser.TRACE_EVENT_INFO*)eventInfoBuffer;
                eventInfo->EventPropertyInfoArray.OutType = RegisteredTraceEventParser.TdhOutputType.HexInt32;

                DynamicTraceEventData template = new RegisteredTraceEventParser.TdhEventParser(eventInfoBuffer, buffer.Length, null, null).ParseEventMetaData();

                Assert.NotNull(template);
                Assert.Equal(new[] { "Field" }, template.PayloadNames);
                Assert.Equal(TdhFormatter.FormatHint.Hex, template.payloadFetches[0].FormatHint);
            }
        }

        [Fact]
        public unsafe void EmbeddedTdhMetadataParser_FormatHintSurvivesSerialization()
        {
            byte[] buffer = CreateSinglePropertyEventInfoBuffer();

            DynamicTraceEventData template;
            fixed (byte* eventInfoBuffer = buffer)
            {
                var eventInfo = (RegisteredTraceEventParser.TRACE_EVENT_INFO*)eventInfoBuffer;
                eventInfo->EventPropertyInfoArray.OutType = RegisteredTraceEventParser.TdhOutputType.HexInt32;
                template = new RegisteredTraceEventParser.TdhEventParser(eventInfoBuffer, buffer.Length, null, null).ParseEventMetaData();
            }
            Assert.NotNull(template);
            Assert.Equal(TdhFormatter.FormatHint.Hex, template.payloadFetches[0].FormatHint);

            // Round-trip the template through FastSerialization and confirm the hint is preserved.
            var stream = new MemoryStream();
            new Serializer(stream, template, leaveOpen: true).Dispose();

            stream.Position = 0;

            using var deserializer = new Deserializer(stream, "test", leaveOpen: true, SerializationSettings.Default);
            deserializer.RegisterFactory(typeof(DynamicTraceEventData), () => new DynamicTraceEventData(null, 0, 0, null, Guid.Empty, 0, null, Guid.Empty, null));
            var roundTripped = (DynamicTraceEventData)deserializer.GetEntryObject();
            Assert.Equal(TdhFormatter.FormatHint.Hex, roundTripped.payloadFetches[0].FormatHint);
        }

        [Fact]
        public unsafe void EmbeddedTdhMetadataParser_RejectsExponentialStructDag()
        {
            // A crafted TRACE_EVENT_INFO whose two struct properties each declare the SAME pair of
            // properties (indices 0 and 1) as their members forms a shared DAG.  Without a cumulative
            // work budget, ParseFields re-parses the same properties and the work doubles at every
            // recursion level (~2^32 invocations from a tiny blob) -> multi-hour hang + OOM.  The
            // PropertyCount work budget must reject this quickly because a property is revisited.
            // (Without the budget this test hangs, which is what makes it a genuine regression.)
            byte[] buffer = CreateRecursiveStructDagEventInfoBuffer();
            fixed (byte* eventInfoBuffer = buffer)
            {
                var parser = new RegisteredTraceEventParser.TdhEventParser(eventInfoBuffer, buffer.Length, null, null);

                Assert.Null(parser.ParseEventMetaData());
            }
        }

        [Fact]
        public unsafe void EmbeddedTdhMetadataParser_RejectsNestedStructArrayPrefixUnderflow()
        {
            // A nested struct whose first (and only) member is a variable-length array whose count
            // index points at the field immediately before the struct frame (startField - 1).  Inside
            // the nested frame curField == 0 and no field has been added yet, so the "length/count is
            // right before the array" prefix logic would index fieldFetches[-1].  The parser must not
            // throw on the untrusted metadata path: it detects the prefix underflow and rejects the
            // template (returns null) rather than crashing.
            byte[] buffer = CreateNestedStructArrayPrefixBuffer();
            fixed (byte* eventInfoBuffer = buffer)
            {
                DynamicTraceEventData template = new RegisteredTraceEventParser.TdhEventParser(
                    eventInfoBuffer, buffer.Length, null, null).ParseEventMetaData();

                Assert.Null(template);
            }
        }

        private static unsafe byte[] CreateRecursiveStructDagEventInfoBuffer()
        {
            byte[] buffer = new byte[EventInfoPropertyArrayOffset + (2 * EventPropertyInfoSize) + 128];
            int stringOffset = EventInfoPropertyArrayOffset + (2 * EventPropertyInfoSize);
            int providerNameOffset = AppendUnicodeString(buffer, ref stringOffset, "Provider");
            int taskNameOffset = AppendUnicodeString(buffer, ref stringOffset, "Task");
            int opcodeNameOffset = AppendUnicodeString(buffer, ref stringOffset, "Opcode");
            int aNameOffset = AppendUnicodeString(buffer, ref stringOffset, "A");
            int bNameOffset = AppendUnicodeString(buffer, ref stringOffset, "B");

            fixed (byte* eventInfoBuffer = buffer)
            {
                var eventInfo = (RegisteredTraceEventParser.TRACE_EVENT_INFO*)eventInfoBuffer;
                eventInfo->ProviderGuid = Guid.NewGuid();
                eventInfo->EventGuid = Guid.NewGuid();
                eventInfo->EventDescriptor.Id = 1;
                eventInfo->ProviderNameOffset = providerNameOffset;
                eventInfo->TaskNameOffset = taskNameOffset;
                eventInfo->OpcodeNameOffset = opcodeNameOffset;
                eventInfo->PropertyCount = 2;
                eventInfo->TopLevelPropertyCount = 2;

                RegisteredTraceEventParser.EVENT_PROPERTY_INFO* properties = &eventInfo->EventPropertyInfoArray;

                // Both properties are structs whose members are the WHOLE property array [0, 2).
                // StructStartIndex=0 / NumOfStructMembers=2 encoded via the InType/OutType union slots.
                for (int i = 0; i < 2; i++)
                {
                    properties[i].Flags = RegisteredTraceEventParser.PROPERTY_FLAGS.Struct;
                    properties[i].InType = (RegisteredTraceEventParser.TdhInputType)0;   // StructStartIndex = 0
                    properties[i].OutType = (RegisteredTraceEventParser.TdhOutputType)2; // NumOfStructMembers = 2
                }
                properties[0].NameOffset = aNameOffset;
                properties[1].NameOffset = bNameOffset;
            }

            return buffer;
        }

        private static unsafe byte[] CreateNestedStructArrayPrefixBuffer()
        {
            byte[] buffer = new byte[EventInfoPropertyArrayOffset + (2 * EventPropertyInfoSize) + 128];
            int stringOffset = EventInfoPropertyArrayOffset + (2 * EventPropertyInfoSize);
            int providerNameOffset = AppendUnicodeString(buffer, ref stringOffset, "Provider");
            int taskNameOffset = AppendUnicodeString(buffer, ref stringOffset, "Task");
            int opcodeNameOffset = AppendUnicodeString(buffer, ref stringOffset, "Opcode");
            int outerNameOffset = AppendUnicodeString(buffer, ref stringOffset, "Outer");
            int innerNameOffset = AppendUnicodeString(buffer, ref stringOffset, "Inner");

            fixed (byte* eventInfoBuffer = buffer)
            {
                var eventInfo = (RegisteredTraceEventParser.TRACE_EVENT_INFO*)eventInfoBuffer;
                eventInfo->ProviderGuid = Guid.NewGuid();
                eventInfo->EventGuid = Guid.NewGuid();
                eventInfo->EventDescriptor.Id = 1;
                eventInfo->ProviderNameOffset = providerNameOffset;
                eventInfo->TaskNameOffset = taskNameOffset;
                eventInfo->OpcodeNameOffset = opcodeNameOffset;
                eventInfo->PropertyCount = 2;
                eventInfo->TopLevelPropertyCount = 1;

                RegisteredTraceEventParser.EVENT_PROPERTY_INFO* properties = &eventInfo->EventPropertyInfoArray;

                // Top-level struct property whose single member is property index 1.
                properties[0].Flags = RegisteredTraceEventParser.PROPERTY_FLAGS.Struct;
                properties[0].NameOffset = outerNameOffset;
                properties[0].InType = (RegisteredTraceEventParser.TdhInputType)1;   // StructStartIndex = 1
                properties[0].OutType = (RegisteredTraceEventParser.TdhOutputType)1; // NumOfStructMembers = 1

                // Nested member: a variable-length (ParamCount) array whose count index points at
                // startField - 1 (= 0), i.e. just before this nested frame.  In the nested frame
                // curField == 0 and fieldFetches is empty, so the prefix removal would underflow.
                properties[1].Flags = RegisteredTraceEventParser.PROPERTY_FLAGS.ParamCount;
                properties[1].NameOffset = innerNameOffset;
                properties[1].InType = RegisteredTraceEventParser.TdhInputType.UInt32;
                properties[1].CountOrCountIndex = 0; // == startField(1) + curField(0) - 1
            }

            return buffer;
        }

        private static unsafe byte[] CreateStructPropertyEventInfoBuffer()
        {
            byte[] buffer = new byte[EventInfoPropertyArrayOffset + (2 * EventPropertyInfoSize) + 128];
            int stringOffset = EventInfoPropertyArrayOffset + (2 * EventPropertyInfoSize);
            int providerNameOffset = AppendUnicodeString(buffer, ref stringOffset, "Provider");
            int taskNameOffset = AppendUnicodeString(buffer, ref stringOffset, "Task");
            int opcodeNameOffset = AppendUnicodeString(buffer, ref stringOffset, "Opcode");
            int outerNameOffset = AppendUnicodeString(buffer, ref stringOffset, "Outer");
            int innerNameOffset = AppendUnicodeString(buffer, ref stringOffset, "Inner");

            fixed (byte* eventInfoBuffer = buffer)
            {
                var eventInfo = (RegisteredTraceEventParser.TRACE_EVENT_INFO*)eventInfoBuffer;
                eventInfo->ProviderGuid = Guid.NewGuid();
                eventInfo->EventGuid = Guid.NewGuid();
                eventInfo->EventDescriptor.Id = 1;
                eventInfo->EventDescriptor.Task = 1;
                eventInfo->EventDescriptor.Opcode = 1;
                eventInfo->ProviderNameOffset = providerNameOffset;
                eventInfo->TaskNameOffset = taskNameOffset;
                eventInfo->OpcodeNameOffset = opcodeNameOffset;
                eventInfo->PropertyCount = 2;
                eventInfo->TopLevelPropertyCount = 1;

                RegisteredTraceEventParser.EVENT_PROPERTY_INFO* properties = &eventInfo->EventPropertyInfoArray;

                // Top-level struct property pointing at property index 1 as its single member.
                // Encode StructStartIndex=1 / NumOfStructMembers=1 via the union members.
                properties[0].Flags = RegisteredTraceEventParser.PROPERTY_FLAGS.Struct;
                properties[0].NameOffset = outerNameOffset;
                properties[0].InType = (RegisteredTraceEventParser.TdhInputType)1;   // StructStartIndex
                properties[0].OutType = (RegisteredTraceEventParser.TdhOutputType)1; // NumOfStructMembers
                // Deliberately set the slot that overlays MapNameOffset to a non-zero garbage
                // value to mimic real TDH output where the struct 'padding' field is not
                // guaranteed to be zero.  ValidateEventInfo must not interpret this as a
                // string offset for struct-typed properties.
                properties[0].MapNameOffset = unchecked((int)0xDEADBEEF);

                // The nested member.
                properties[1].NameOffset = innerNameOffset;
                properties[1].InType = RegisteredTraceEventParser.TdhInputType.UInt32;
            }

            return buffer;
        }

        private static unsafe byte[] CreateSinglePropertyEventInfoBuffer()
        {
            byte[] buffer = new byte[EventInfoPropertyArrayOffset + EventPropertyInfoSize + 128];
            int stringOffset = EventInfoPropertyArrayOffset + EventPropertyInfoSize;
            int providerNameOffset = AppendUnicodeString(buffer, ref stringOffset, "Provider");
            int taskNameOffset = AppendUnicodeString(buffer, ref stringOffset, "Task");
            int opcodeNameOffset = AppendUnicodeString(buffer, ref stringOffset, "Opcode");
            int propertyNameOffset = AppendUnicodeString(buffer, ref stringOffset, "Field");

            fixed (byte* eventInfoBuffer = buffer)
            {
                var eventInfo = (RegisteredTraceEventParser.TRACE_EVENT_INFO*)eventInfoBuffer;
                eventInfo->ProviderGuid = Guid.NewGuid();
                eventInfo->EventGuid = Guid.NewGuid();
                eventInfo->EventDescriptor.Id = 1;
                eventInfo->EventDescriptor.Task = 1;
                eventInfo->EventDescriptor.Opcode = 1;
                eventInfo->ProviderNameOffset = providerNameOffset;
                eventInfo->TaskNameOffset = taskNameOffset;
                eventInfo->OpcodeNameOffset = opcodeNameOffset;
                eventInfo->PropertyCount = 1;
                eventInfo->TopLevelPropertyCount = 1;

                RegisteredTraceEventParser.EVENT_PROPERTY_INFO* propertyInfo = &eventInfo->EventPropertyInfoArray;
                propertyInfo->NameOffset = propertyNameOffset;
                propertyInfo->InType = RegisteredTraceEventParser.TdhInputType.UInt32;
            }

            return buffer;
        }

        private static unsafe byte[] CreateMapInfoBuffer()
        {
            byte[] buffer = new byte[EventMapInfoEntryArrayOffset + EventMapEntrySize + 128];
            int stringOffset = EventMapInfoEntryArrayOffset + EventMapEntrySize;
            int mapNameOffset = AppendUnicodeString(buffer, ref stringOffset, "Map");
            int entryNameOffset = AppendUnicodeString(buffer, ref stringOffset, "Entry");

            fixed (byte* eventMapBuffer = buffer)
            {
                var eventMap = (RegisteredTraceEventParser.EVENT_MAP_INFO*)eventMapBuffer;
                eventMap->NameOffset = mapNameOffset;
                eventMap->Flag = RegisteredTraceEventParser.MAP_FLAGS.EVENTMAP_INFO_FLAG_MANIFEST_VALUEMAP;
                eventMap->EntryCount = 1;
                eventMap->MapEntryArray.NameOffset = entryNameOffset;
                eventMap->MapEntryArray.Value = 1;
            }

            return buffer;
        }

        private static int AppendUnicodeString(byte[] buffer, ref int offset, string value)
        {
            byte[] bytes = Encoding.Unicode.GetBytes(value + '\0');
            int originalOffset = offset;
            Buffer.BlockCopy(bytes, 0, buffer, offset, bytes.Length);
            offset += bytes.Length;
            return originalOffset;
        }

        private static readonly int EventInfoPropertyArrayOffset = (int)Marshal.OffsetOf(typeof(RegisteredTraceEventParser.TRACE_EVENT_INFO), "EventPropertyInfoArray");
        private static readonly int EventPropertyInfoSize = Marshal.SizeOf(typeof(RegisteredTraceEventParser.EVENT_PROPERTY_INFO));
        private static readonly int EventMapInfoEntryArrayOffset = (int)Marshal.OffsetOf(typeof(RegisteredTraceEventParser.EVENT_MAP_INFO), "MapEntryArray");
        private static readonly int EventMapEntrySize = Marshal.SizeOf(typeof(RegisteredTraceEventParser.EVENT_MAP_ENTRY));

        // Every attribute of 'element' as "name=value", sorted by name and separated by spaces, so that one comparison
        // checks both the values and that there are no others.
        private static string Attributes(XmlElement element)
        {
            return string.Join(" ", element.Attributes.Cast<XmlAttribute>().OrderBy(a => a.Name, StringComparer.Ordinal).Select(a => a.Name + "=" + a.Value));
        }

        // The UTF-16 code units of 'text' in hex, for messages about strings with unprintable characters.
        private static string Hex(string text)
        {
            return string.Join(" ", text.Select(c => ((int)c).ToString("X4")));
        }

        // True if XmlWriter can write 'text' as an attribute value, as GetManifestForRegisteredProvider does.
        private static bool IsWritableAsXmlAttribute(string text)
        {
            try
            {
                using (var writer = XmlWriter.Create(new StringBuilder()))
                {
                    writer.WriteStartElement("string");
                    writer.WriteAttributeString("value", text);
                    writer.WriteEndElement();
                }
                return true;
            }
            catch (ArgumentException)
            {
                return false;
            }
        }

        #region Event Log API Helpers

        /// <summary>
        /// An event of a publisher as the Event Log API (wevtapi) describes it.
        /// </summary>
        private class EventLogEvent
        {
            // The channel value, 0 if the event is not logged to a channel.
            public uint Channel;
            // The message as EvtFormatMessage formats it, or null if the event has none.
            public string Message;
        }

        /// <summary>
        /// Each event of 'publisherName' as the Event Log API (wevtapi) describes it, keyed by "Id/Version". Channels
        /// are read only if 'includeChannels', and messages formatted only if 'includeMessages'.
        /// </summary>
        private static Dictionary<string, EventLogEvent> GetEventLogEvents(string publisherName, bool includeChannels, bool includeMessages)
        {
            const int EvtEventMetadataEventID = 0;
            const int EvtEventMetadataEventVersion = 1;
            const int EvtEventMetadataEventChannel = 2;
            const int EvtEventMetadataEventMessageID = 7;
            const int EvtFormatMessageId = 8;
            const int ErrorInsufficientBuffer = 122;
            const int ErrorNoMoreItems = 259;
            const uint NoMessage = 0xFFFFFFFF;

            var events = new Dictionary<string, EventLogEvent>();
            IntPtr publisher = EvtOpenPublisherMetadata(IntPtr.Zero, publisherName, null, 0, 0);
            Assert.True(publisher != IntPtr.Zero, $"EvtOpenPublisherMetadata({publisherName}) failed: {Marshal.GetLastWin32Error()}");
            IntPtr enumerator = IntPtr.Zero;
            try
            {
                enumerator = EvtOpenEventMetadataEnum(publisher, 0);
                Assert.True(enumerator != IntPtr.Zero, $"EvtOpenEventMetadataEnum failed: {Marshal.GetLastWin32Error()}");

                for (; ; )
                {
                    IntPtr eventMetadata = EvtNextEventMetadata(enumerator, 0);
                    if (eventMetadata == IntPtr.Zero)
                    {
                        // Only ERROR_NO_MORE_ITEMS is the end; any other error would leave the events incomplete.
                        int nextError = Marshal.GetLastWin32Error();
                        Assert.True(nextError == ErrorNoMoreItems, $"EvtNextEventMetadata failed: {nextError}");
                        break;
                    }

                    try
                    {
                        uint id = GetEventMetadataUInt32(eventMetadata, EvtEventMetadataEventID);
                        uint version = GetEventMetadataUInt32(eventMetadata, EvtEventMetadataEventVersion);
                        var evt = new EventLogEvent();
                        if (includeChannels)
                        {
                            evt.Channel = GetEventMetadataUInt32(eventMetadata, EvtEventMetadataEventChannel);
                        }

                        uint messageId = includeMessages ? GetEventMetadataUInt32(eventMetadata, EvtEventMetadataEventMessageID) : NoMessage;
                        if (messageId != NoMessage)
                        {
                            var buffer = new StringBuilder(1024);
                            int used;
                            bool formatted = EvtFormatMessage(publisher, IntPtr.Zero, messageId, 0, IntPtr.Zero, EvtFormatMessageId, buffer.Capacity, buffer, out used);
                            int error = formatted ? 0 : Marshal.GetLastWin32Error();
                            if (!formatted && error == ErrorInsufficientBuffer)
                            {
                                buffer = new StringBuilder(used);
                                formatted = EvtFormatMessage(publisher, IntPtr.Zero, messageId, 0, IntPtr.Zero, EvtFormatMessageId, buffer.Capacity, buffer, out used);
                                error = formatted ? 0 : Marshal.GetLastWin32Error();
                            }
                            Assert.True(formatted, $"EvtFormatMessage(0x{messageId:X8}) for event {id}/{version} failed: {error}");
                            evt.Message = buffer.ToString();
                        }

                        string key = id + "/" + version;
                        Assert.False(events.ContainsKey(key), $"Two Event Log events are {key}; the tests key events by Id/Version");
                        events.Add(key, evt);
                    }
                    finally
                    {
                        EvtClose(eventMetadata);
                    }
                }
            }
            finally
            {
                if (enumerator != IntPtr.Zero)
                {
                    EvtClose(enumerator);
                }
                EvtClose(publisher);
            }

            return events;
        }

        /// <summary>
        /// The channels 'publisherName''s Event Log registration references (declared or imported), as the Event Log
        /// API (wevtapi) reports them: channel path -> channel value.
        /// </summary>
        private static Dictionary<string, uint> GetEventLogChannelReferences(string publisherName)
        {
            const int PublisherMetadataChannelReferences = 6;
            const int PublisherMetadataChannelReferencePath = 7;
            const int PublisherMetadataChannelReferenceID = 9;
            const int EvtVarTypeString = 1;
            const int EvtVarTypeUInt32 = 8;
            const int EvtVarTypeEvtHandle = 32;
            const int BufferSize = 1024;

            var references = new Dictionary<string, uint>();
            IntPtr publisher = EvtOpenPublisherMetadata(IntPtr.Zero, publisherName, null, 0, 0);
            Assert.True(publisher != IntPtr.Zero, $"EvtOpenPublisherMetadata({publisherName}) failed: {Marshal.GetLastWin32Error()}");
            IntPtr buffer = Marshal.AllocHGlobal(BufferSize);
            IntPtr array = IntPtr.Zero;
            try
            {
                int used;
                Assert.True(EvtGetPublisherMetadataProperty(publisher, PublisherMetadataChannelReferences, 0, BufferSize, buffer, out used),
                    $"EvtGetPublisherMetadataProperty(ChannelReferences) failed: {Marshal.GetLastWin32Error()}");
                Assert.Equal(EvtVarTypeEvtHandle, Marshal.ReadInt32(buffer, 12));
                array = Marshal.ReadIntPtr(buffer);

                int count;
                Assert.True(EvtGetObjectArraySize(array, out count), $"EvtGetObjectArraySize failed: {Marshal.GetLastWin32Error()}");
                for (int i = 0; i < count; i++)
                {
                    Assert.True(EvtGetObjectArrayProperty(array, PublisherMetadataChannelReferencePath, i, 0, BufferSize, buffer, out used),
                        $"EvtGetObjectArrayProperty(Path, {i}) failed: {Marshal.GetLastWin32Error()}");
                    Assert.Equal(EvtVarTypeString, Marshal.ReadInt32(buffer, 12));
                    string path = Marshal.PtrToStringUni(Marshal.ReadIntPtr(buffer));

                    Assert.True(EvtGetObjectArrayProperty(array, PublisherMetadataChannelReferenceID, i, 0, BufferSize, buffer, out used),
                        $"EvtGetObjectArrayProperty(ID, {i}) failed: {Marshal.GetLastWin32Error()}");
                    Assert.Equal(EvtVarTypeUInt32, Marshal.ReadInt32(buffer, 12));
                    references.Add(path, (uint)Marshal.ReadInt32(buffer));
                }
            }
            finally
            {
                if (array != IntPtr.Zero)
                {
                    EvtClose(array);
                }
                Marshal.FreeHGlobal(buffer);
                EvtClose(publisher);
            }

            return references;
        }

        // Reads an EvtVarTypeUInt32 property of an event metadata handle. EVT_VARIANT is an 8-byte value union, then
        // a DWORD Count, then a DWORD Type.
        private static uint GetEventMetadataUInt32(IntPtr eventMetadata, int propertyId)
        {
            const int EvtVariantSize = 16;
            const int EvtVarTypeUInt32 = 8;
            IntPtr variant = Marshal.AllocHGlobal(EvtVariantSize);
            try
            {
                int used;
                Assert.True(EvtGetEventMetadataProperty(eventMetadata, propertyId, 0, EvtVariantSize, variant, out used),
                    $"EvtGetEventMetadataProperty({propertyId}) failed: {Marshal.GetLastWin32Error()}");
                Assert.Equal(EvtVarTypeUInt32, Marshal.ReadInt32(variant, 12));
                return (uint)Marshal.ReadInt32(variant);
            }
            finally
            {
                Marshal.FreeHGlobal(variant);
            }
        }

        [DllImport("wevtapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr EvtOpenPublisherMetadata(IntPtr session, string publisherId, string logFilePath, int locale, int flags);

        [DllImport("wevtapi.dll", SetLastError = true)]
        private static extern bool EvtGetPublisherMetadataProperty(IntPtr publisherMetadata, int propertyId, int flags, int bufferSize, IntPtr buffer, out int bufferUsed);

        [DllImport("wevtapi.dll", SetLastError = true)]
        private static extern bool EvtGetObjectArraySize(IntPtr objectArray, out int objectArraySize);

        [DllImport("wevtapi.dll", SetLastError = true)]
        private static extern bool EvtGetObjectArrayProperty(IntPtr objectArray, int propertyId, int arrayIndex, int flags, int bufferSize, IntPtr buffer, out int bufferUsed);

        [DllImport("wevtapi.dll", SetLastError = true)]
        private static extern IntPtr EvtOpenEventMetadataEnum(IntPtr publisherMetadata, int flags);

        [DllImport("wevtapi.dll", SetLastError = true)]
        private static extern IntPtr EvtNextEventMetadata(IntPtr eventMetadataEnum, int flags);

        [DllImport("wevtapi.dll", SetLastError = true)]
        private static extern bool EvtGetEventMetadataProperty(IntPtr eventMetadata, int propertyId, int flags, int bufferSize, IntPtr buffer, out int bufferUsed);

        [DllImport("wevtapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool EvtFormatMessage(IntPtr publisherMetadata, IntPtr eventHandle, uint messageId, int valueCount, IntPtr values, int flags, int bufferSize, StringBuilder buffer, out int bufferUsed);

        [DllImport("wevtapi.dll")]
        private static extern bool EvtClose(IntPtr handle);

        #endregion
    }
}
