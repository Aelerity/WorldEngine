using System.Globalization;
using System.Text;

namespace WorldEngine.Core.Import
{
    /// <summary>The hand-written JSON of the saved report and the panel: a string as a JSON string literal.</summary>
    internal static class JsonText
    {
        /// <summary>The value in double quotes, with quotes, backslashes and control characters escaped; nothing else is.</summary>
        public static string Quote(string value)
        {
            var s = new StringBuilder(value.Length + 2).Append('"');
            foreach (char c in value)
            {
                if (c == '"' || c == '\\') s.Append('\\').Append(c);
                else if (c < ' ') s.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                else s.Append(c);
            }
            return s.Append('"').ToString();
        }
    }
}
