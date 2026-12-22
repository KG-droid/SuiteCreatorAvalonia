using SuiteCreatorAvalonia.Models.Common;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SuiteCreatorAvalonia.Models.Package
{
    public partial class MSIxPkg : MSIx
    {
        private string? _msixPath;
        public string? MSIxPath 
        {
            get { return _msixPath; }
            set { 
                _msixPath = value; 
                MSIxFile = Path.GetFileName(value ?? string.Empty);
            }
        }

        protected MSIxPkg(MSIxPkg source) : base(source)
        {
            MSIxPath = source.MSIxPath;
        }

        public MSIxPkg() : base() {}

        public override MSIxPkg Clone()
        {
            return new MSIxPkg(this);
        }

        public override void UpdateFrom(Stage stage)
        {
            base.UpdateFrom(stage);
            if (stage is MSIxPkg msixPkg)
            {
                MSIxPath = msixPkg.MSIxPath;
            }
        }

        /// <summary>
        /// Each dependency's file on this machine, with its path in the package's folder in the built suite. They are
        /// numbered, as dependencies for different architectures can have the same file name.
        /// </summary>
        public List<(string Source, string BundledPath)> GetBundledDependents(bool isRollback)
        {
            if (!HasDependents || Dependents == null) return new List<(string, string)>();
            string folder = isRollback ? Path.Combine("Rollback", "Dependencies") : "Dependencies";
            return Dependents.Select((d, i) => (d, Path.Combine(folder, (i + 1).ToString(), Path.GetFileName(d)))).ToList();
        }

        public override string? Validate()
        {
            if (!File.Exists(MSIxPath))
            {
                return $"The MSIx: {MSIxPath}, cannot be found.";
            }
            return base.Validate();
        }
    }
}
