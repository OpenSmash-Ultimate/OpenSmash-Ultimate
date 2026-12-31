// How loud the menus' sounds are beside each other. Each is measured and brought to a level of its own, so that the game's sounds and
// the ones made here sit alike: the game's bank has 16 dB between its cursor and its Ready to Fight (13.0.5, measured with its own
// volumes), as its mixer and its music are around them, and here there is nothing around them.
namespace OpenSmash.Visuals;

static class SoundLevel
{
    /// <summary>decibels at full volume: the loudest tenth of a second, weighted as in ITU-R BS.1770 (about as long as the ear
    /// takes to hear how loud a short sound is)</summary>
    internal static double Wanted(MenuSound sound) => sound switch
    {
        // heard again and again: quietest
        MenuSound.Edge => -41, MenuSound.Move or MenuSound.Step or MenuSound.Erase => -28, MenuSound.Type => -27,
        // an answer to a press
        MenuSound.On or MenuSound.Off or MenuSound.Edit or MenuSound.Bump => -24, MenuSound.Question or MenuSound.Page or MenuSound.Reset => -22, MenuSound.Back or MenuSound.Delete => -21,
        MenuSound.Choose or MenuSound.Done or MenuSound.Land => -20,
        _ => -16,   // (the game starts)
    };
    const double Most = 4;       // (a sound that is almost nothing stays so: no more than 12 dB louder than it came)
    const double Highest = .9;   // (no sample goes above this)

    /// <summary>what the samples are multiplied with for the level wanted of this sound</summary>
    internal static double Gain(MenuSound sound, OpenSmash.Core.GameSound at)
    {
        double peak = 0; foreach (short v in at.Samples) peak = Math.Max(peak, Math.Abs((double)v)); peak /= 32768;
        return peak == 0 ? 0 : Math.Min(Highest / peak, Math.Min(Most, Math.Pow(10, (Wanted(sound) - Loudness(at)) / 20)));
    }

    /// <summary>the loudest tenth of a second in decibels; silence is -120</summary>
    internal static double Loudness(OpenSmash.Core.GameSound at)
    {
        int n = at.Samples.Length / at.Channels, window = at.Rate / 10; var power = new double[n + window];
        for (int c = 0; c < at.Channels; c++)
        {
            // (BS.1770's two filters, a high shelf and a high pass, for any rate)
            double k = Math.Tan(Math.PI * 1681.974450955533 / at.Rate), q = .7071752369554196, high = Math.Pow(10, 3.999843853973347 / 20), mid = Math.Pow(high, .4996667741545416), a0 = 1 + k / q + k * k;
            double b0 = (high + mid * k / q + k * k) / a0, b1 = 2 * (k * k - high) / a0, b2 = (high - mid * k / q + k * k) / a0, a1 = 2 * (k * k - 1) / a0, a2 = (1 - k / q + k * k) / a0;
            k = Math.Tan(Math.PI * 38.13547087602444 / at.Rate); q = .5003270373238773; a0 = 1 + k / q + k * k; double c1 = 2 * (k * k - 1) / a0, c2 = (1 - k / q + k * k) / a0;
            double s1 = 0, s2 = 0, t1 = 0, t2 = 0;
            for (int i = 0; i < power.Length; i++)
            {
                double v = i < n ? at.Samples[i * at.Channels + c] / 32768.0 : 0, u = b0 * v + s1; s1 = b1 * v - a1 * u + s2; s2 = b2 * v - a2 * u;
                double w = u + t1; t1 = -2 * u - c1 * w + t2; t2 = u - c2 * w; power[i] += w * w;
            }
        }
        double sum = 0, most = 0;
        for (int i = 0; i < power.Length; i++) { sum += power[i] - (i >= window ? power[i - window] : 0); most = Math.Max(most, sum); }
        return most <= 0 ? -120 : Math.Max(-120, 10 * Math.Log10(most / window));
    }

    /// <summary>without the silence before it (page_change comes 34 ms after its start): the press is answered at once</summary>
    internal static OpenSmash.Core.GameSound Prompt(OpenSmash.Core.GameSound at)
    {
        int peak = 0; foreach (short v in at.Samples) peak = Math.Max(peak, Math.Abs((int)v));
        int first = Array.FindIndex(at.Samples, v => Math.Abs((int)v) * 100 > peak); if (first <= 0) return at;
        first = Math.Max(0, first / at.Channels - at.Rate / 1000) * at.Channels;   // (a millisecond of it stays)
        return first == 0 ? at : at with { Samples = at.Samples[first..] };
    }
}
