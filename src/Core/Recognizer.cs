// Speech recognition with GigaAM (RNN-T) through ONNX Runtime, CPU only.
//
// Audio -> log-mel features -> encoder -> greedy RNN-T decoding -> text. v3 decodes
// in the loop below (decoder and joint networks per frame), v4 inside its own
// advance.onnx. Mirrors giga_core.py step by step.

using Microsoft.ML.OnnxRuntime;

namespace GigaPisar.Core;

public sealed class Recognizer : IDisposable
{
    /// <summary>v4 makes up a word ("Okay.") out of near silence where v3 returned nothing, so a take
    /// whose loudest 100 ms stay under this is not recognized at all.</summary>
    public const float SilenceDb = -40f;
    public const double MaxChunkSeconds = 24.0;   // the model is trained on clips up to 25 s
    private const int MaxSymbolsPerFrame = 3;

    /// <summary>The model that can listen while the person speaks, when that is the one in use.</summary>
    public TinyAsr? Tiny { get; }
    private readonly InferenceSession _encoder = null!;       // the rest is GigaAM's
    private readonly InferenceSession? _decoder;
    private readonly InferenceSession? _joint;
    private readonly InferenceSession? _advance;
    private readonly int _head;
    private readonly Tokenizer _tokenizer = null!;
    private readonly Features _features = null!;
    private readonly ModelConfig _cfg = null!;
    private readonly RunOptions _runOptions = new();

    public string ModelDir { get; }
    public SpeechModel Model { get; }
    public int SampleRate => Tiny != null ? 16000 : _cfg.Features.SampleRate;

    public static bool ModelExists(string dir) => SpeechModel.All.Any(m => m.ExistsIn(dir));

    /// <summary>Loads the model to use from <paramref name="modelDir"/>; if it does not load (a damaged
    /// file), the other one, so that a broken new model never leaves a person without dictation.</summary>
    public static Recognizer Open(string modelDir, string? chosen, int threads = 0)
    {
        Exception failure = new FileNotFoundException("No speech model in " + modelDir);
        foreach (var model in SpeechModel.Present(modelDir, chosen))
        {
            try { return new Recognizer(modelDir, model, threads); }
            catch (Exception e) { failure = e; }
        }
        throw failure;
    }

    public Recognizer(string modelDir, SpeechModel model, int threads = 0)
    {
        ModelDir = modelDir;
        Model = model;
        if (model.IsTiny) { Tiny = new TinyAsr(modelDir); return; }
        string ModelName = model.Name;
        _cfg = ModelConfig.Load(Path.Combine(modelDir, model.Config));
        _features = new Features(_cfg.Features);
        // onnxruntime reports usage events to Microsoft through Windows diagnostics; the app sends nothing anywhere.
        OrtEnv.Instance().DisableTelemetryEvents();

        using var options = new SessionOptions
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            IntraOpNumThreads = threads > 0 ? threads : Math.Min(4, Environment.ProcessorCount),
            LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR,
        };
        // Prepacking keeps a second, reordered copy of the int8 weights: about 190 MB more memory for
        // bit-identical encoder output and no measurable speed-up with this model.
        options.AddSessionConfigEntry("session.disable_prepacking", "1");

        _tokenizer = new Tokenizer(Path.Combine(modelDir, model.TokenizerFile));
        _encoder = new InferenceSession(Path.Combine(modelDir, ModelName + "_encoder.onnx"), options);
        try
        {
            if (model.IsV4)
            {
                // The encoder outputs the projections of every head; we read the one with punctuation.
                _head = Math.Max(0, _cfg.Heads.IndexOf("e2e"));
                _advance = new InferenceSession(Path.Combine(modelDir, ModelName + "_advance.onnx"), options);
            }
            else
            {
                _decoder = new InferenceSession(Path.Combine(modelDir, ModelName + "_decoder.onnx"), options);
                _joint = new InferenceSession(Path.Combine(modelDir, ModelName + "_joint.onnx"), options);
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>
    /// The loudest 100 ms of a take, dB of full scale. The first 0.3 s are left out: the start sound
    /// from the speakers lands there and is louder than the room. A take too short to measure passes as loud.
    /// </summary>
    public static float Loudness(ReadOnlySpan<float> samples, int rate)
    {
        int window = rate / 10;
        int from = Math.Min(samples.Length, rate * 3 / 10);
        if (samples.Length - from < window / 2) return 0;
        float peak = 0;
        for (int i = from; i < samples.Length; i += window)
        {
            int to = Math.Min(samples.Length, i + window);
            float sum = 0;
            for (int j = i; j < to; j++) sum += samples[j] * samples[j];
            peak = Math.Max(peak, MathF.Sqrt(sum / (to - i)));
        }
        return Math.Max(-100f, 20f * MathF.Log10(peak + 1e-10f));
    }

    /// <summary>Recognizes a recording of any length; long ones are split at pauses.</summary>
    public string Transcribe(float[] samples, int rate)
    {
        if (rate != SampleRate)
            throw new ArgumentException($"Expected {SampleRate} Hz audio, got {rate} Hz");
        if (Tiny != null) return Tiny.Transcribe(samples);   // it hears pauses itself, so a long take goes in whole
        if (_advance != null && Loudness(samples, rate) < SilenceDb) return "";

        double total = (double)samples.Length / rate;
        if (total <= MaxChunkSeconds + 1) return TranscribeChunk(samples);

        var bounds = AudioUtils.ChunkBounds(total, AudioUtils.Silences(samples, rate), MaxChunkSeconds);
        var parts = new List<string>();
        foreach (var (a, b) in bounds)
        {
            int from = Math.Min(samples.Length, (int)(a * rate));
            int to = Math.Min(samples.Length, (int)(b * rate));
            if (to > from)
            {
                var text = TranscribeChunk(samples.AsSpan(from, to - from));
                if (text.Length > 0) parts.Add(text);
            }
        }
        return string.Join(' ', parts);
    }

    /// <summary>Recognizes one chunk that fits into a single model pass.</summary>
    public string TranscribeChunk(ReadOnlySpan<float> wave)
    {
        if (wave.Length < _cfg.Features.WinLength) return "";
        var (feats, frames) = _features.Compute(wave);
        if (frames == 0) return "";

        int nMels = _cfg.Features.NMels;
        var lengths = new long[] { _features.OutLen(wave.Length) };

        using var featsValue = OrtValue.CreateTensorValueFromMemory(OrtMemoryInfo.DefaultInstance,
            feats.AsMemory(), new long[] { 1, nMels, frames });
        using var lenValue = OrtValue.CreateTensorValueFromMemory(OrtMemoryInfo.DefaultInstance,
            lengths.AsMemory(), new long[] { 1 });

        using var encOut = _encoder.Run(_runOptions,
            new Dictionary<string, OrtValue> { ["audio_signal"] = featsValue, ["length"] = lenValue },
            _encoder.OutputNames);

        if (_advance != null) return DecodeV4(encOut);

        var encShape = encOut[0].GetTensorTypeAndShape().Shape;   // [1, encD, encT]
        int encD = (int)encShape[1], encT = (int)encShape[2];
        var encoded = encOut[0].GetTensorDataAsSpan<float>().ToArray();
        // The export takes int64 lengths but returns encoded_len as int32; a re-export may change this.
        int encLen = Math.Min((int)encOut[1].GetTensorDataAsSpan<int>()[0], encT);

        return _tokenizer.Decode(GreedyRnnt(encoded, encD, encT, encLen));
    }

    /// <summary>
    /// v4: the encoder returned the lengths and the projections of the heads [heads, 1, frames, 320].
    /// advance.onnx turns them into tokens [steps, heads, 1]; a step with nothing to say is -1.
    /// </summary>
    private string DecodeV4(IDisposableReadOnlyCollection<OrtValue> encOut)
    {
        if (encOut.Count < 2) throw new InvalidDataException($"The encoder returned {encOut.Count} outputs instead of two");
        using var advanceOut = _advance!.Run(_runOptions,
            new Dictionary<string, OrtValue> { ["projected"] = encOut[1], ["lengths"] = encOut[0] },
            _advance.OutputNames);

        var shape = advanceOut[0].GetTensorTypeAndShape().Shape;
        if (shape.Length != 3) return "";
        long steps = shape[0], heads = shape[1], batch = shape[2];
        var tokens = advanceOut[0].GetTensorDataAsSpan<long>();
        if (tokens.Length == 0) return "";
        if (_head >= heads || tokens.Length != steps * heads * batch)
            throw new InvalidDataException($"The model returned tokens of an unexpected shape: [{string.Join(", ", shape)}]");

        var ids = new List<int>((int)steps);
        for (long step = 0; step < steps; step++)
        {
            long id = tokens[(int)((step * heads + _head) * batch)];
            if (id >= 0) ids.Add((int)id);
        }
        return _tokenizer.Decode(ids);
    }

    private List<int> GreedyRnnt(float[] encoded, int encD, int encT, int encLen)
    {
        var _decoder = this._decoder!;
        var _joint = this._joint!;
        int hidden = _cfg.PredHidden, layers = _cfg.PredLayers;
        int blank = _tokenizer.BlankId;
        var hyp = new List<int>();

        var stateShape = new long[] { layers, 1, hidden };
        var zeros = new float[layers * hidden];
        var h = new float[layers * hidden];
        var c = new float[layers * hidden];
        var label = new long[] { blank };
        var frame = new float[encD];
        var dec = new float[hidden];
        bool started = false;   // decoder state is all zeros until the first symbol

        var decInputs = new Dictionary<string, OrtValue>(3);
        var jointInputs = new Dictionary<string, OrtValue>(2);

        for (int t = 0; t < encLen; t++)
        {
            // element (0, d, t) lives at d * encT + t
            for (int d = 0; d < encD; d++) frame[d] = encoded[d * encT + t];

            for (int s = 0; s < MaxSymbolsPerFrame; s++)
            {
                label[0] = started ? label[0] : blank;
                using var xValue = OrtValue.CreateTensorValueFromMemory(OrtMemoryInfo.DefaultInstance, label.AsMemory(), new long[] { 1, 1 });
                using var hValue = OrtValue.CreateTensorValueFromMemory(OrtMemoryInfo.DefaultInstance, (started ? h : zeros).AsMemory(), stateShape);
                using var cValue = OrtValue.CreateTensorValueFromMemory(OrtMemoryInfo.DefaultInstance, (started ? c : zeros).AsMemory(), stateShape);
                decInputs["x"] = xValue; decInputs["hi"] = hValue; decInputs["ci"] = cValue;

                using var decOut = _decoder.Run(_runOptions, decInputs, _decoder.OutputNames);
                decOut[0].GetTensorDataAsSpan<float>().CopyTo(dec);

                // dec arrives as [1,1,320]; the joint wants [1,320,1] — same numbers, different declared shape
                using var encValue = OrtValue.CreateTensorValueFromMemory(OrtMemoryInfo.DefaultInstance, frame.AsMemory(), new long[] { 1, encD, 1 });
                using var decValue = OrtValue.CreateTensorValueFromMemory(OrtMemoryInfo.DefaultInstance, dec.AsMemory(), new long[] { 1, hidden, 1 });
                jointInputs["enc"] = encValue; jointInputs["dec"] = decValue;

                using var jointOut = _joint.Run(_runOptions, jointInputs, _joint.OutputNames);
                var logits = jointOut[0].GetTensorDataAsSpan<float>();
                if (logits.Length != blank + 1)
                    throw new InvalidDataException($"Tokenizer has {blank} pieces but the joint network outputs {logits.Length} classes");
                int best = 0;
                float bestValue = float.NegativeInfinity;
                for (int i = 0; i < logits.Length; i++)
                    if (logits[i] > bestValue) { bestValue = logits[i]; best = i; }

                if (best == blank) break;

                hyp.Add(best);
                label[0] = best;
                decOut[1].GetTensorDataAsSpan<float>().CopyTo(h);
                decOut[2].GetTensorDataAsSpan<float>().CopyTo(c);
                started = true;
            }
        }
        return hyp;
    }

    public void Dispose()
    {
        _runOptions.Dispose();
        Tiny?.Dispose();
        _encoder?.Dispose();
        _decoder?.Dispose();
        _joint?.Dispose();
        _advance?.Dispose();
    }
}
