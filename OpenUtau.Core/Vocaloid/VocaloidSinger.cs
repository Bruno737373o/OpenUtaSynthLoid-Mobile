using System;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Vocaloid {
    public sealed class VocaloidSinger : USinger {
        public VocaloidBankInfo BankInfo { get; }

        public override string Id => $"vocaloid:{BankInfo.Name}";
        public override string Name => BankInfo.Name;
        public override USingerType SingerType => USingerType.Vocaloid;
        public override string BasePath => BankInfo.Directory;
        public override string Location => BankInfo.Directory;
        public override string Author => BankInfo.Family == VocaloidBankFamily.Vocaloid6 ? "Vocaloid 6" : "Vocaloid 4";
        public override string DefaultPhonemizer => "OpenUtau.Core.Vocaloid.VocaloidPhonemizer";

        public VocaloidSinger(VocaloidBankInfo bankInfo) {
            BankInfo = bankInfo ?? throw new ArgumentNullException(nameof(bankInfo));
            found = true;
            loaded = true;
        }
    }
}
