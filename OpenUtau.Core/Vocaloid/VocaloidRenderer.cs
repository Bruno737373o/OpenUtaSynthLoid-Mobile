if (VocaloidNativeBridge.TryRenderPhrase(bank.Family, bank.Directory, scoreJson, out var nativeSamples, out var error)) {
    result.samples = nativeSamples;
} else {
    Log.Warning("Vocaloid render unavailable for {Bank} ({Family}): {Error}", bank.Name, bank.Family, error);
    result.samples = new float[sampleCount];
}
