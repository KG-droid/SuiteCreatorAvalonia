using SuiteCreatorAvalonia.Models.Common;
using System.Text;

namespace SuiteOperations
{
    internal static class CommandText
    {
        /// <summary>
        /// Joins the parts of a command into the text to run. Where a bundled file ends up is out of the packager's
        /// hands (an uninstall runs it from under Program Files), so its path is quoted if it has a space, unless
        /// they have already put it in quotes. Everything typed by the packager is left exactly as it is.
        /// </summary>
        public static string Join(IEnumerable<VariableText> parts)
        {
            StringBuilder command = new();
            bool isInsideQuotes = false;
            foreach (VariableText part in parts)
            {
                string? value = part?.GetValue();
                if (string.IsNullOrEmpty(value)) continue;

                if (part is RelativeFileVar && value.Contains(' ') && !isInsideQuotes)
                    value = $"\"{value}\"";
                if (value.Count(c => c == '"') % 2 != 0)
                    isInsideQuotes = !isInsideQuotes;
                command.Append(value);
            }
            return command.ToString();
        }
    }
}
