using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Parsers;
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
        /// Test that without GenerateValidManifest, events without a task keep task 0.  Microsoft-Windows-Security-Kerberos's
        /// events all have task 0.
        /// </summary>
        [WindowsFact]
        public void GetManifestForRegisteredProvider_DeclaresTask0WithoutGenerateValidManifest()
        {
            XmlNamespaceManager nsmgr;
            XmlDocument manifest = LoadManifest("Microsoft-Windows-Security-Kerberos", ManifestGenerationOptions.None, out nsmgr);

            Assert.NotNull(manifest.SelectSingleNode("//e:tasks/e:task[@value='0']", nsmgr));
        }

        /// <summary>
        /// Test that GenerateValidManifest neither declares task 0 nor gives it to events without a task.
        /// Microsoft-Windows-Security-Kerberos's events all have task 0.
        /// </summary>
        [WindowsFact]
        public void GetManifestForRegisteredProvider_GenerateValidManifestDeclaresNoTask0()
        {
            XmlNamespaceManager nsmgr;
            XmlDocument manifest = LoadManifest("Microsoft-Windows-Security-Kerberos", ManifestGenerationOptions.GenerateValidManifest, out nsmgr);

            Assert.Null(manifest.SelectSingleNode("//e:tasks/e:task[@value='0']", nsmgr));
            XmlNodeList events = manifest.SelectNodes("//e:events/e:event", nsmgr);
            Assert.True(events.Count > 0);
            foreach (XmlElement eventNode in events)
            {
                Assert.False(eventNode.HasAttribute("task"), $"Event {eventNode.GetAttribute("value")} has task '{eventNode.GetAttribute("task")}'");
            }
        }

        /// <summary>
        /// Test that GenerateValidManifest names events without a task by their event id (Event_&lt;id&gt;) or Event Log
        /// message id (Message_0x&lt;id&gt;).  Microsoft-Windows-Security-Kerberos's events all have task 0.
        /// </summary>
        [WindowsFact]
        public void GetManifestForRegisteredProvider_NamesTasklessEventsById()
        {
            XmlNamespaceManager nsmgr;
            XmlDocument manifest = LoadManifest("Microsoft-Windows-Security-Kerberos", ManifestGenerationOptions.GenerateValidManifest, out nsmgr);

            XmlNodeList events = manifest.SelectNodes("//e:events/e:event", nsmgr);
            Assert.True(events.Count > 0);
            foreach (XmlElement eventNode in events)
            {
                string symbol = eventNode.GetAttribute("symbol");
                Assert.True(symbol.StartsWith("Event_") || symbol.StartsWith("Message_0x"), $"Event {eventNode.GetAttribute("value")} is named '{symbol}'");
            }
        }

        /// <summary>
        /// Test that GenerateValidManifest writes an Event Log event's message id as its value, with the
        /// win:EventlogClassic keyword that mc.exe needs to accept it, and no version, since the message id holds the
        /// event's Version byte.  Microsoft-Windows-Security-Kerberos has Event Log
        /// events, such as 0x0000000D and 0x8000000D (both Id 13, Version 0).
        /// </summary>
        [WindowsFact]
        public void GetManifestForRegisteredProvider_WritesEventLogMessageIds()
        {
            XmlNamespaceManager nsmgr;
            XmlDocument manifest = LoadManifest("Microsoft-Windows-Security-Kerberos", ManifestGenerationOptions.GenerateValidManifest, out nsmgr);

            XmlNodeList events = manifest.SelectNodes("//e:events/e:event[starts-with(@symbol, 'Message_0x')]", nsmgr);
            Assert.True(events.Count > 0);
            foreach (XmlElement eventNode in events)
            {
                string symbol = eventNode.GetAttribute("symbol");
                Assert.Equal("0x" + symbol.Substring("Message_0x".Length), eventNode.GetAttribute("value"));
                Assert.Contains("win:EventlogClassic", eventNode.GetAttribute("keywords").Split(' '));
                Assert.False(eventNode.HasAttribute("version"));
            }
        }

        /// <summary>
        /// Test that with GenerateValidManifest, no two events share a value and version, which mc.exe rejects.
        /// Microsoft-Windows-Security-Kerberos's Event Log events 0x0000000D and 0x8000000D are both Id 13, Version 0.
        /// </summary>
        [WindowsFact]
        public void GetManifestForRegisteredProvider_GivesEventsUniqueValuesAndVersions()
        {
            XmlNamespaceManager nsmgr;
            XmlDocument manifest = LoadManifest("Microsoft-Windows-Security-Kerberos", ManifestGenerationOptions.GenerateValidManifest, out nsmgr);

            var identities = new HashSet<string>();
            foreach (XmlElement eventNode in manifest.SelectNodes("//e:events/e:event", nsmgr))
            {
                string identity = eventNode.GetAttribute("value") + "/" + eventNode.GetAttribute("version");
                Assert.True(identities.Add(identity), $"Events share value and version {identity}");
            }
        }

        /// <summary>
        /// Test that with GenerateValidManifest, tasks use the manifest's names rather than their display text.
        /// Microsoft-Windows-DotNETRuntime's task 1 is named GarbageCollection; its display text is GC.
        /// </summary>
        [WindowsFact]
        public void GetManifestForRegisteredProvider_UsesTaskNames()
        {
            XmlNamespaceManager nsmgr;
            XmlDocument manifest = LoadManifest("Microsoft-Windows-DotNETRuntime", ManifestGenerationOptions.GenerateValidManifest, out nsmgr);

            var task = (XmlElement)manifest.SelectSingleNode("//e:tasks/e:task[@value='1']", nsmgr);
            Assert.NotNull(task);
            Assert.Equal("GarbageCollection", task.GetAttribute("name"));
        }

        /// <summary>
        /// Test that with GenerateValidManifest, a task's message is its display text.  Microsoft-Windows-DotNETRuntime's
        /// task 1 (GarbageCollection) has the display text GC.
        /// </summary>
        [WindowsFact]
        public void GetManifestForRegisteredProvider_KeepsTaskMessages()
        {
            XmlNamespaceManager nsmgr;
            XmlDocument manifest = LoadManifest("Microsoft-Windows-DotNETRuntime", ManifestGenerationOptions.GenerateValidManifest, out nsmgr);

            var task = (XmlElement)manifest.SelectSingleNode("//e:tasks/e:task[@value='1']", nsmgr);
            Assert.NotNull(task);
            Assert.Equal("GC", GetMessageText(manifest, nsmgr, task));
        }

        /// <summary>
        /// Test that with GenerateValidManifest, event symbols and template ids are C identifiers.
        /// Microsoft-Windows-DotNETRuntime has many events and templates.
        /// </summary>
        [WindowsFact]
        public void GetManifestForRegisteredProvider_WritesLegalSymbols()
        {
            XmlNamespaceManager nsmgr;
            XmlDocument manifest = LoadManifest("Microsoft-Windows-DotNETRuntime", ManifestGenerationOptions.GenerateValidManifest, out nsmgr);

            var symbol = new Regex("^[_a-zA-Z][_0-9a-zA-Z]*$");
            foreach (XmlElement eventNode in manifest.SelectNodes("//e:events/e:event", nsmgr))
            {
                Assert.Matches(symbol, eventNode.GetAttribute("symbol"));
            }
            foreach (XmlElement template in manifest.SelectNodes("//e:templates/e:template", nsmgr))
            {
                Assert.Matches(symbol, template.GetAttribute("tid"));
            }
        }

        /// <summary>
        /// Test that with GenerateValidManifest, a namespace prefix in a task name is kept and declared.
        /// Microsoft-Windows-TaskScheduler's task 100 is task:JobExecute, whose prefix its own manifest declares but TDH
        /// does not report.
        /// </summary>
        [WindowsFact]
        public void GetManifestForRegisteredProvider_DeclaresTaskNamePrefixes()
        {
            XmlNamespaceManager nsmgr;
            XmlDocument manifest = LoadManifest("Microsoft-Windows-TaskScheduler", ManifestGenerationOptions.GenerateValidManifest, out nsmgr);

            var task = (XmlElement)manifest.SelectSingleNode("//e:tasks/e:task[@value='100']", nsmgr);
            Assert.NotNull(task);
            Assert.Equal("task:JobExecute", task.GetAttribute("name"));
            Assert.False(string.IsNullOrEmpty(task.GetNamespaceOfPrefix("task")), "Prefix 'task' is not declared");
        }

        /// <summary>
        /// Test that with GenerateValidManifest, a keyword's message is its display text.  Microsoft-Windows-DotNETRuntime's
        /// GCKeyword has the display text GC.
        /// </summary>
        [WindowsFact]
        public void GetManifestForRegisteredProvider_KeepsKeywordMessages()
        {
            XmlNamespaceManager nsmgr;
            XmlDocument manifest = LoadManifest("Microsoft-Windows-DotNETRuntime", ManifestGenerationOptions.GenerateValidManifest, out nsmgr);

            var keyword = (XmlElement)manifest.SelectSingleNode("//e:keywords/e:keyword[@name='GCKeyword']", nsmgr);
            Assert.NotNull(keyword);
            Assert.Equal("GC", GetMessageText(manifest, nsmgr, keyword));
        }

        /// <summary>
        /// Test that with GenerateValidManifest, a namespace prefix in a keyword name is declared.
        /// Microsoft-Windows-TCPIP's keywords use the ut prefix (e.g. ut:TcpipEndpoint).
        /// </summary>
        [WindowsFact]
        public void GetManifestForRegisteredProvider_DeclaresKeywordNamePrefixes()
        {
            XmlNamespaceManager nsmgr;
            XmlDocument manifest = LoadManifest("Microsoft-Windows-TCPIP", ManifestGenerationOptions.GenerateValidManifest, out nsmgr);

            var keyword = (XmlElement)manifest.SelectSingleNode("//e:keywords/e:keyword[starts-with(@name, 'ut:')]", nsmgr);
            Assert.NotNull(keyword);
            Assert.False(string.IsNullOrEmpty(keyword.GetNamespaceOfPrefix("ut")), "Prefix 'ut' is not declared");
        }

        /// <summary>
        /// Test that with GenerateValidManifest, an opcode the provider declares for all tasks is declared once, for the
        /// provider, and not inside the task of an event that uses it.  Microsoft-Windows-Services event 105 is in task
        /// ServiceStatusChange and uses the provider's StatusChange opcode.
        /// </summary>
        [WindowsFact]
        public void GetManifestForRegisteredProvider_DeclaresProviderLevelOpcodesOnce()
        {
            XmlNamespaceManager nsmgr;
            XmlDocument manifest = LoadManifest("Microsoft-Windows-Services", ManifestGenerationOptions.GenerateValidManifest, out nsmgr);

            var eventNode = (XmlElement)manifest.SelectSingleNode("//e:events/e:event[@value='105']", nsmgr);
            Assert.NotNull(eventNode);
            string opcode = eventNode.GetAttribute("opcode");
            Assert.Equal("StatusChange", opcode);
            Assert.Equal(1, manifest.SelectNodes($"//e:provider/e:opcodes/e:opcode[@name='{opcode}']", nsmgr).Count);
            Assert.Equal(0, manifest.SelectNodes($"//e:tasks/e:task/e:opcodes/e:opcode[@name='{opcode}']", nsmgr).Count);
        }

        /// <summary>
        /// Test that with GenerateValidManifest, an event whose name another event has gets its event id, after an
        /// underscore when the name ends in a digit.  Microsoft-Windows-Kernel-Processor-Power's events 55 and 56 are both
        /// in task Summary2, so event 56 is Summary2_56.
        /// </summary>
        [WindowsFact]
        public void GetManifestForRegisteredProvider_GivesClashingNamesTheEventId()
        {
            XmlNamespaceManager nsmgr;
            XmlDocument manifest = LoadManifest("Microsoft-Windows-Kernel-Processor-Power", ManifestGenerationOptions.GenerateValidManifest, out nsmgr);

            var eventNode = (XmlElement)manifest.SelectSingleNode("//e:events/e:event[@value='56']", nsmgr);
            Assert.NotNull(eventNode);
            Assert.Equal("Summary2_56", eventNode.GetAttribute("symbol"));
        }

        /// <summary>
        /// Test that with GenerateValidManifest, events use winmeta.xml's names for its opcodes (0-9 and 240-255), which
        /// the provider does not declare.  Microsoft-Windows-Spell-Checking uses win:Receive (240).
        /// </summary>
        [WindowsFact]
        public void GetManifestForRegisteredProvider_UsesWinmetaOpcodeNames()
        {
            XmlNamespaceManager nsmgr;
            XmlDocument manifest = LoadManifest("Microsoft-Windows-Spell-Checking", ManifestGenerationOptions.GenerateValidManifest, out nsmgr);

            foreach (XmlElement opcode in manifest.SelectNodes("//e:opcodes/e:opcode", nsmgr))
            {
                int value = int.Parse(opcode.GetAttribute("value"));
                Assert.True(10 <= value && value <= 239, $"Opcode '{opcode.GetAttribute("name")}' with value {value} is declared");
            }
            Assert.NotEmpty(manifest.SelectNodes("//e:events/e:event[@opcode='win:Receive']", nsmgr).Cast<XmlElement>());
        }

        /// <summary>
        /// Test that with GenerateValidManifest, events list winmeta.xml's keywords 48-54 by name and the provider does
        /// not declare them.  Microsoft-Windows-Services event 101 has win:ResponseTime (0x1000000000000).
        /// </summary>
        [WindowsFact]
        public void GetManifestForRegisteredProvider_UsesWinmetaKeywordNames()
        {
            XmlNamespaceManager nsmgr;
            XmlDocument manifest = LoadManifest("Microsoft-Windows-Services", ManifestGenerationOptions.GenerateValidManifest, out nsmgr);

            foreach (XmlElement keyword in manifest.SelectNodes("//e:keywords/e:keyword", nsmgr))
            {
                Assert.False(keyword.GetAttribute("name").StartsWith("win:"), $"The provider declares winmeta.xml's keyword '{keyword.GetAttribute("name")}'");
            }

            var eventNode = (XmlElement)manifest.SelectSingleNode("//e:events/e:event[@value='101']", nsmgr);
            Assert.NotNull(eventNode);
            Assert.Contains("win:ResponseTime", eventNode.GetAttribute("keywords").Split(' '));
        }

        /// <summary>
        /// Test that without GenerateValidManifest, winmeta.xml's keywords 48-54 are still left out, as they always have
        /// been.  Microsoft-Windows-Services event 101 has win:ResponseTime (0x1000000000000).
        /// </summary>
        [WindowsFact]
        public void GetManifestForRegisteredProvider_OmitsWinmetaKeywordsWithoutGenerateValidManifest()
        {
            XmlNamespaceManager nsmgr;
            XmlDocument manifest = LoadManifest("Microsoft-Windows-Services", ManifestGenerationOptions.None, out nsmgr);

            var eventNode = (XmlElement)manifest.SelectSingleNode("//e:events/e:event[@value='101']", nsmgr);
            Assert.NotNull(eventNode);
            Assert.DoesNotContain("win:ResponseTime", eventNode.GetAttribute("keywords").Split(' '));
        }

        /// <summary>
        /// Test that with GenerateValidManifest, event levels use winmeta.xml's names and the provider's own levels are
        /// declared.  Microsoft-Windows-TCPIP defines TcpSummary (16) and TcpIpPerPacket (17); Microsoft-JScript has
        /// events at level 0, which winmeta.xml calls win:LogAlways.
        /// </summary>
        [WindowsFact]
        public void GetManifestForRegisteredProvider_DeclaresEventLevels()
        {
            XmlNamespaceManager nsmgr;
            XmlDocument tcpip = LoadManifest("Microsoft-Windows-TCPIP", ManifestGenerationOptions.GenerateValidManifest, out nsmgr);
            var declaredLevels = new Dictionary<string, string>();
            foreach (XmlElement level in tcpip.SelectNodes("//e:levels/e:level", nsmgr))
            {
                declaredLevels[level.GetAttribute("name")] = level.GetAttribute("value");
            }
            Assert.Equal("16", declaredLevels["TcpSummary"]);
            Assert.Equal("17", declaredLevels["TcpIpPerPacket"]);
            Assert.NotEmpty(tcpip.SelectNodes("//e:events/e:event[@level='TcpSummary']", nsmgr).Cast<XmlElement>());

            XmlDocument jscript = LoadManifest("Microsoft-JScript", ManifestGenerationOptions.GenerateValidManifest, out nsmgr);
            Assert.NotEmpty(jscript.SelectNodes("//e:events/e:event[@level='win:LogAlways']", nsmgr).Cast<XmlElement>());
        }

        /// <summary>
        /// Test that without GenerateValidManifest, level 0 keeps the name it has always had (win:Always), which
        /// readers of existing manifests may depend on.  Microsoft-JScript has events at level 0.
        /// </summary>
        [WindowsFact]
        public void GetManifestForRegisteredProvider_KeepsLevelNamesWithoutGenerateValidManifest()
        {
            XmlNamespaceManager nsmgr;
            XmlDocument manifest = LoadManifest("Microsoft-JScript", ManifestGenerationOptions.None, out nsmgr);

            Assert.NotEmpty(manifest.SelectNodes("//e:events/e:event[@level='win:Always']", nsmgr).Cast<XmlElement>());
            Assert.Empty(manifest.SelectNodes("//e:levels", nsmgr).Cast<XmlElement>());
        }

        [Fact]
        public void GetLevelName_NamesUndeclaredLevels()
        {
            var providerLevels = new SortedDictionary<int, KeyValuePair<string, string>>();
            var levelNames = new HashSet<string>();

            // winmeta.xml's levels (0-15) keep its names and are not declared.
            Assert.Equal("win:LogAlways", RegisteredTraceEventParser.GetLevelName(providerLevels, levelNames, 0));
            Assert.Equal("win:ReservedLevel15", RegisteredTraceEventParser.GetLevelName(providerLevels, levelNames, 15));
            Assert.Empty(providerLevels);

            // A level the provider does not declare is declared as level_<value>, unique among the level names.
            levelNames.Add("level_20");
            Assert.Equal("level_20_20", RegisteredTraceEventParser.GetLevelName(providerLevels, levelNames, 20));
            Assert.Equal("level_20_20", providerLevels[20].Key);
            Assert.Equal("level_20_20", RegisteredTraceEventParser.GetLevelName(providerLevels, levelNames, 20));
        }

        [Fact]
        public void WinmetaNames_MatchesWinmetaXml()
        {
            // The test project copies src\related\EventRegister\winmeta.xml to inputs\winmeta.xml.
            var winmeta = new XmlDocument();
            winmeta.Load(Path.Combine(AppContext.BaseDirectory, "inputs", "winmeta.xml"));
            var opcodes = new Dictionary<int, string>();
            foreach (XmlElement opcode in winmeta.SelectNodes("//*[local-name()='opcode']"))
            {
                opcodes.Add(int.Parse(opcode.GetAttribute("value")), opcode.GetAttribute("name"));
            }
            var levels = new Dictionary<int, string>();
            foreach (XmlElement level in winmeta.SelectNodes("//*[local-name()='level']"))
            {
                levels.Add(int.Parse(level.GetAttribute("value")), level.GetAttribute("name"));
            }
            Assert.NotEmpty(opcodes);
            Assert.NotEmpty(levels);

            for (int value = -1; value <= byte.MaxValue + 1; value++)
            {
                string name;
                Assert.Equal(opcodes.TryGetValue(value, out name) ? name : null, WinmetaNames.GetOpcodeName(value));
                Assert.Equal(levels.TryGetValue(value, out name) ? name : null, WinmetaNames.GetLevelName(value));
            }
        }

        [Fact]
        public void MakeLegalName_KeepsThePrefixAsWritten()
        {
            // A valid prefix keeps its spelling, so acme-etw and acme_etw stay distinct; the rest of the name is cleaned.
            Assert.Equal("acme-etw:Detail_A", RegisteredTraceEventParser.MakeLegalName("acme-etw:Detail-A"));
            Assert.Equal("acme_etw:DetailA", RegisteredTraceEventParser.MakeLegalName("acme_etw:Detail A"));

            // Spaces are removed before the prefix is checked (TDH can report a display name such as "Task ID: Open").
            Assert.Equal("TaskID:Open", RegisteredTraceEventParser.MakeLegalName("Task ID: Open"));

            // A ':' that does not follow a valid prefix becomes '_'.
            Assert.Equal("_1acme_Detail", RegisteredTraceEventParser.MakeLegalName("1acme:Detail"));
            Assert.Equal("Events__Open", RegisteredTraceEventParser.MakeLegalName("Events::Open"));
            Assert.Equal("xmlns_Detail", RegisteredTraceEventParser.MakeLegalName("xmlns:Detail"));
            Assert.Equal("Detail_A", RegisteredTraceEventParser.MakeLegalName("Detail-A"));

            // Other characters a name cannot contain become '_', and a name cannot start with a digit.
            Assert.Equal("Dynamicmemory_SLP_", RegisteredTraceEventParser.MakeLegalName("Dynamic memory (SLP)"));
            Assert.Equal("MidiRT:PerformI_O", RegisteredTraceEventParser.MakeLegalName("MidiRT: Perform I/O"));
            Assert.Equal("acme:_2D", RegisteredTraceEventParser.MakeLegalName("acme:2D"));
            Assert.Equal("_2D_Create", RegisteredTraceEventParser.MakeLegalName("2D: Create"));

            // Nothing usable left gives "", so the caller can use a generated name.
            Assert.Equal("", RegisteredTraceEventParser.MakeLegalName(" "));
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

        /// <summary>
        /// Returns the provider's manifest, with 'nsmgr' mapping the prefix e to the manifest namespace.
        /// </summary>
        private static XmlDocument LoadManifest(string providerName, ManifestGenerationOptions options, out XmlNamespaceManager nsmgr)
        {
            var manifest = new XmlDocument();
            manifest.LoadXml(RegisteredTraceEventParser.GetManifestForRegisteredProvider(providerName, options));
            nsmgr = new XmlNamespaceManager(manifest.NameTable);
            nsmgr.AddNamespace("e", "http://schemas.microsoft.com/win/2004/08/events");
            return manifest;
        }

        /// <summary>
        /// Returns the string-table text that 'element''s message attribute refers to, or null if there is none.
        /// </summary>
        private static string GetMessageText(XmlDocument manifest, XmlNamespaceManager nsmgr, XmlElement element)
        {
            string messageId = element.GetAttribute("message").Substring("$(string.".Length).TrimEnd(')');
            var message = (XmlElement)manifest.SelectSingleNode($"//e:stringTable/e:string[@id='{messageId}']", nsmgr);
            return message?.GetAttribute("value");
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
    }
}
