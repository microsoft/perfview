namespace Microsoft.Diagnostics.Tracing.Parsers
{
    /// <summary>
    /// The opcodes, levels and keywords that winmeta.xml defines, which manifests refer to by their win: names and
    /// providers cannot declare themselves.
    /// </summary>
    internal static class WinmetaNames
    {
        /// <summary>
        /// Returns winmeta.xml's name for 'opcode' (for example "win:Start"), or null if winmeta.xml does not define it.
        /// winmeta.xml defines 0-9, win:Receive (240) and win:ReservedOpcode241 to 255.
        /// </summary>
        internal static string GetOpcodeName(int opcode)
        {
            if (0 <= opcode && opcode < s_opcodeNames.Length)
            {
                return s_opcodeNames[opcode];
            }
            if (opcode == ReceiveOpcode)
            {
                return "win:Receive";
            }
            if (ReceiveOpcode < opcode && opcode <= byte.MaxValue)
            {
                return "win:ReservedOpcode" + opcode.ToString();
            }

            return null;
        }

        /// <summary>
        /// Returns winmeta.xml's name for 'level' (for example "win:LogAlways"), or null if winmeta.xml does not define it.
        /// winmeta.xml defines levels 0-15, so a provider cannot declare them.
        /// </summary>
        internal static string GetLevelName(int level)
        {
            return 0 <= level && level < s_levelNames.Length ? s_levelNames[level] : null;
        }

        /// <summary>
        /// Returns winmeta.xml's name for the keyword bit 'keyword' (for example "win:ResponseTime" for
        /// 0x1000000000000), or null if it is not one of the keywords 48-54.
        /// </summary>
        internal static string GetKeywordName(ulong keyword)
        {
            for (int i = 0; i < s_keywordNames.Length; i++)
            {
                if (keyword == 1UL << (FirstKeywordBit + i))
                {
                    return s_keywordNames[i];
                }
            }

            return null;
        }

        #region private
        // The bit of winmeta.xml's first keyword in s_keywordNames.
        private const int FirstKeywordBit = 48;

        // winmeta.xml's names for keywords 48-54, indexed by bit - FirstKeywordBit.  Windows SDK 10.0.26100's winmeta.xml
        // calls bit 49 win:ReservedKeyword49 (so its mc.exe rejects win:WDIContext), and src\related\EventRegister\winmeta.xml
        // calls bit 48 win:ReservedKeyword48.
        // win:EventlogClassic (55) is not here: with it, mc.exe takes an event's value as its Event Log message id.
        // winmeta.xml reserves bits 56-63 for channel information.
        private static readonly string[] s_keywordNames =
        {
            "win:ResponseTime", "win:WDIContext", "win:WDIDiag", "win:SQM", "win:AuditFailure", "win:AuditSuccess",
            "win:CorrelationHint",
        };

        // winmeta.xml's win:Receive opcode.  Opcodes above it are winmeta.xml's reserved opcodes.
        private const int ReceiveOpcode = 240;

        // winmeta.xml's names for opcodes 0-9, indexed by opcode.
        private static readonly string[] s_opcodeNames =
        {
            "win:Info", "win:Start", "win:Stop", "win:DC_Start", "win:DC_Stop",
            "win:Extension", "win:Reply", "win:Resume", "win:Suspend", "win:Send",
        };

        // winmeta.xml's names for levels 0-15, indexed by level.  6-15 are reserved, but some providers use them.
        private static readonly string[] s_levelNames =
        {
            "win:LogAlways", "win:Critical", "win:Error", "win:Warning", "win:Informational", "win:Verbose",
            "win:ReservedLevel6", "win:ReservedLevel7", "win:ReservedLevel8", "win:ReservedLevel9", "win:ReservedLevel10",
            "win:ReservedLevel11", "win:ReservedLevel12", "win:ReservedLevel13", "win:ReservedLevel14", "win:ReservedLevel15",
        };
        #endregion
    }
}
