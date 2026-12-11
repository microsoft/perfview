namespace Microsoft.Diagnostics.Tracing.Parsers
{
    /// <summary>
    /// The opcodes and levels that winmeta.xml defines, which manifests refer to by their win: names and providers cannot
    /// declare themselves.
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

        #region private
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
