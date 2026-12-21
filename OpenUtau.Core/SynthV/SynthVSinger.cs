using System.Collections.Generic;
using System.IO;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.SynthV {
    public sealed class SynthVSinger : USinger {
        public SynthVBankInfo BankInfo { get; }

        public override string Id => $"synthv:{BankInfo.Name}";
        public override string Name => BankInfo.Name;
        public override USingerType SingerType => USingerType.SynthV;
        public override string BasePath => BankInfo.Directory;
        public override string Location => BankInfo.Directory;
        public override string Author => "SynthV Bank";
        public override string Voice => BankInfo.Family.ToString();
        public override string Version => BankInfo.ValidatedFiles.Count.ToString();
        public override string OtherInfo => $"{BankInfo.Family} | {BankInfo.ValidatedFiles.Count} validated model(s) | {BankInfo.NofsRecordCount} NOFS record(s)";
        public override IList<string> Errors => new List<string>();
        public override IList<USubbank> Subbanks => new List<USubbank>();
        public override string DefaultPhonemizer => "OpenUtau.Core.SynthV.SynthVAutoLanguagePhonemizer";

        public SynthVSinger(SynthVBankInfo bankInfo) {
            BankInfo = bankInfo;
            found = Directory.Exists(bankInfo.Directory);
            loaded = found;
        }

        public override void EnsureLoaded() {
            loaded = Directory.Exists(BankInfo.Directory);
        }

        public override void Reload() {
            var refreshed = SynthVBankReader.InspectBank(BankInfo.Directory);
            if (refreshed != null) {
                BankInfo.Family = refreshed.Family;
                BankInfo.ModelFiles = refreshed.ModelFiles;
                BankInfo.ValidatedFiles = refreshed.ValidatedFiles;
                BankInfo.NofsRecordCount = refreshed.NofsRecordCount;
            }
            loaded = Directory.Exists(BankInfo.Directory);
        }
    }
}
