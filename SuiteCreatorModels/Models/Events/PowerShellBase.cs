using AvaloniaEdit.Document;
using Newtonsoft.Json;
using SuiteCreatorAvalonia.Enums;

namespace SuiteCreatorAvalonia.Models.Events
{
    public partial class PowerShellBase : EventCore
    {
        public string? ScriptName { get; set; }
        public string? ScriptPath { get; set; }
        public TextDocument? ScriptDoc { get; set; }
        public string? ScriptArgs { get; set; }
        public Contexts? Context { get; set; }

        // Populated at runtime by SuiteExecutor path resolution when the deployed script package
        // contains a "Support" subfolder — the script is launched with this as its working directory.
        public string? SupportFilesDir { get; set; }

        // The package (Other, Other Removal, or MSI with adjacent files) whose bundled files this script works on (null when not linked).
        // When set, the script runs with that package's folder as its working directory.
        public Guid? LinkedPackageId { get; set; }

        // Populated at runtime by SuiteExecutor path resolution from LinkedPackageId. Never stored, as it is
        // only valid for the suite root the current run was started from.
        [JsonIgnore]
        public string? LinkedPackageDir { get; set; }

        public override PowerShellBase Clone()
        {
            return new PowerShellBase
            {
                Id = Id,
                ScriptName = ScriptName,
                ScriptPath = ScriptPath,
                ScriptDoc = ScriptDoc != null ? new TextDocument(ScriptDoc?.Text) : null,
                ScriptArgs = ScriptArgs,
                Context = Context,
                SupportFilesDir = SupportFilesDir,
                LinkedPackageId = LinkedPackageId,
                LinkedPackageDir = LinkedPackageDir,
                Schedules = Schedules.ConvertAll(s => s.Clone()),
            };
        }
        public override void UpdateFrom(EventCore ecore)
        {
            if (ecore is not PowerShellBase powershell) return;
            Id = powershell.Id;
            ScriptName = powershell.ScriptName;
            ScriptPath = powershell.ScriptPath;
            if (ScriptDoc == null)
                ScriptDoc = powershell.ScriptDoc != null ? new TextDocument(powershell.ScriptDoc.Text) : null;
            else if (!string.Equals(ScriptDoc.Text, powershell.ScriptDoc?.Text ?? string.Empty, StringComparison.Ordinal))
                ScriptDoc.Text = powershell.ScriptDoc?.Text ?? string.Empty;
            ScriptArgs = powershell.ScriptArgs;
            Context = powershell.Context;
            SupportFilesDir = powershell.SupportFilesDir;
            LinkedPackageId = powershell.LinkedPackageId;
            LinkedPackageDir = powershell.LinkedPackageDir;
            Schedules = powershell.Schedules.ConvertAll(s => s.Clone());
        }
        public override string? Validate()
        {
            if (string.IsNullOrWhiteSpace(ScriptName))
            {
                return "Script name cannot be empty.";
            }
            if (string.IsNullOrWhiteSpace(ScriptPath) && string.IsNullOrWhiteSpace(ScriptDoc?.Text))
            {
                return "No Script path and document provided";
            }
            if (Context == null || !System.Enum.IsDefined(typeof(Contexts), Context))
            {
                return "A Context must be defined";
            }
            return null;
        }
    }
}
