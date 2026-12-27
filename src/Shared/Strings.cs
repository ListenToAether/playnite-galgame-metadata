using System;

namespace GalgameMetadata.Shared
{
    /// <summary>
    /// Two-language string table for the plugin UI (settings view and the manual selection
    /// window). The selected language is stored per plugin in PluginSettings.UiLanguage.
    /// </summary>
    public static class L
    {
        private static string _ui = "zh";
        private static readonly object Sync = new object();

        /// <summary>"zh" or "en". Anything else falls back to Chinese.</summary>
        public static string Ui
        {
            get { lock (Sync) { return _ui; } }
            set { lock (Sync) { _ui = IsEnglish(value) ? "en" : "zh"; } }
        }

        public static bool English
        {
            get { lock (Sync) { return _ui == "en"; } }
        }

        public static bool IsEnglish(string value)
        {
            return string.Equals(value, "en", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Returns the English text when the UI language is English, otherwise the Chinese one.</summary>
        public static string T(string zh, string en)
        {
            return English ? en : zh;
        }
    }
}
