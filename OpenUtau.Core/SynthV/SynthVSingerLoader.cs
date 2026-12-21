using System;
using System.Collections.Generic;
using System.Linq;
using OpenUtau.Core.Ustx;
using Serilog;

namespace OpenUtau.Core.SynthV {
    public static class SynthVSingerLoader {
        public static IEnumerable<USinger> FindAllSingers() {
            var singers = new List<USinger>();
            try {
                string root = PathManager.Inst.SingersPath;
                var banks = SynthVBankReader.ScanDirectory(root);
                singers.AddRange(banks.Select(b => (USinger)new SynthVSinger(b)));
            } catch (Exception e) {
                Log.Error(e, "Failed to scan SynthV voicebanks.");
            }
            return singers;
        }
    }
}
