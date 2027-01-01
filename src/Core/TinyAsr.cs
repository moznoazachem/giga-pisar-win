// TinyASR by Telegram: a small speech model (Russian, English, Ukrainian) with its own library,
// tinyasr.dll, built from source by .github/workflows/build.yml. It hears a take while the person
// is still speaking, so the words can be shown at once. Everything runs on this computer.

using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace GigaPisar.Core;

public sealed class TinyAsr : IDisposable
{
    private const int Step = 1600;      // 100 ms
    private const int LeadIn = 8000;    // speech at the very first sample is lost without a quiet start

    private readonly object _gate = new();
    private IntPtr _models;
    private int _sessions;
    private bool _disposed;

    public TinyAsr(string modelDir)
    {
        var err = new byte[512];
        // From memory: the library reads paths as UTF-8, and a Windows user name may be anything.
        var asr = File.ReadAllBytes(Path.Combine(modelDir, SpeechModel.Tiny.Config));
        var vad = File.ReadAllBytes(Path.Combine(modelDir, "tinyasr_vad.onnx"));
        _models = tinyasr_load(asr, (nuint)asr.Length, vad, (nuint)vad.Length, err, (nuint)err.Length);
        if (_models == IntPtr.Zero) throw new InvalidDataException("TinyASR: " + Text(err));
        tinyasr_set_threads(_models, (uint)Math.Clamp(Environment.ProcessorCount / 2, 1, 4));
    }

    public string Transcribe(float[] samples)
    {
        using var session = new Session(this);
        session.Push(samples);
        return session.Finish();
    }

    /// <summary>The model goes once the last session using it has ended.</summary>
    public void Dispose()
    {
        lock (_gate) { _disposed = true; FreeIfUnused(); }
    }

    private void FreeIfUnused()
    {
        if (!_disposed || _sessions > 0 || _models == IntPtr.Zero) return;
        tinyasr_free(_models);
        _models = IntPtr.Zero;
    }

    /// <summary>One recording. One thread at a time.</summary>
    private sealed class Session : IDisposable
    {
        private readonly TinyAsr _owner;
        private IntPtr _session;
        private readonly StringBuilder _settled = new();
        private string _tentative = "";

        public Session(TinyAsr owner)
        {
            _owner = owner;
            lock (owner._gate)
            {
                ObjectDisposedException.ThrowIf(owner._disposed, owner);
                var err = new byte[512];
                _session = tinyasr_session_new(owner._models, "ru", IntPtr.Zero, 0, 0, err, (nuint)err.Length);
                if (_session == IntPtr.Zero) throw new InvalidDataException("TinyASR: " + Text(err));
                owner._sessions++;
            }
            Push(new float[LeadIn]);
        }

        public string Settled => _settled.ToString().Trim();
        public string Tentative => _tentative.Trim();

        public unsafe void Push(ReadOnlySpan<float> samples)
        {
            fixed (float* p = samples)
                for (int i = 0; i < samples.Length; i += Step)
                    Take(tinyasr_session_push(_session, p + i, (nuint)Math.Min(Step, samples.Length - i)));
        }

        public string Finish()
        {
            Take(tinyasr_session_finish(_session));
            _tentative = "";
            return Settled;
        }

        private void Take(IntPtr json)
        {
            if (Marshal.PtrToStringUTF8(json) is not { Length: > 2 } text) return;
            using var events = JsonDocument.Parse(text);
            foreach (var e in events.RootElement.EnumerateArray())
                switch (e.GetProperty("type").GetString())
                {
                    case "commit": _settled.Append(Words(e, "words")); _tentative = ""; break;
                    case "replace": _settled.Clear().Append(Words(e, "words")); _tentative = ""; break;
                    case "partial": _tentative = Words(e, "open") + Words(e, "tail"); break;
                }
        }

        /// <summary>Each word carries the space before it.</summary>
        private static string Words(JsonElement e, string list)
        {
            if (!e.TryGetProperty(list, out var words)) return "";
            var text = new StringBuilder();
            foreach (var w in words.EnumerateArray())
            {
                if (!(w.TryGetProperty("join", out var join) && join.ValueKind == JsonValueKind.True)) text.Append(' ');
                text.Append(w.GetProperty("text").GetString());
            }
            return text.ToString();
        }

        public void Dispose()
        {
            if (_session == IntPtr.Zero) return;
            tinyasr_session_free(_session);
            _session = IntPtr.Zero;
            lock (_owner._gate) { _owner._sessions--; _owner.FreeIfUnused(); }
        }
    }

    /// <summary>A take recognized while it is being spoken: fed from the capture thread, heard on its own task.</summary>
    public sealed class Live
    {
        private readonly Channel<float[]> _audio = Channel.CreateUnbounded<float[]>(new() { SingleReader = true });
        private readonly Task<string?> _work;
        private long _fed;
        private volatile bool _cancelled;

        /// <param name="model">The model, perhaps still loading.</param>
        /// <param name="onText">The settled words and the ones that may still change; called on the worker.</param>
        public Live(Task<Recognizer> model, Action<string, string> onText) => _work = Task.Run(() => RunAsync(model, onText));

        public void Feed(ReadOnlySpan<float> chunk)
        {
            Interlocked.Add(ref _fed, chunk.Length);
            _audio.Writer.TryWrite(chunk.ToArray());
        }

        private async Task<string?> RunAsync(Task<Recognizer> model, Action<string, string> onText)
        {
            if ((await model).Tiny is not { } tiny) return null;
            using var session = new Session(tiny);
            var shown = ("", "");
            await foreach (var chunk in _audio.Reader.ReadAllAsync())
            {
                if (_cancelled) return null;
                session.Push(chunk);
                var now = (session.Settled, session.Tentative);
                if (now != shown) { shown = now; onText(now.Item1, now.Item2); }
            }
            return _cancelled ? null : session.Finish();
        }

        /// <summary>The whole text; null when it did not hear all of the take, which then has to be recognized anew.</summary>
        public async Task<string?> FinishAsync(int samples)
        {
            _audio.Writer.TryComplete();
            var text = await _work;
            return Math.Abs(Interlocked.Read(ref _fed) - samples) < Recorder16k / 5 ? text : null;
        }

        public void Cancel()
        {
            _cancelled = true;
            _audio.Writer.TryComplete();
            _ = _work.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        }

        private const int Recorder16k = 16000;
    }

    private static string Text(byte[] buffer) => Encoding.UTF8.GetString(buffer, 0, Math.Max(0, Array.IndexOf(buffer, (byte)0)));

    private const string Dll = "tinyasr";
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern IntPtr tinyasr_load(byte[] asr, nuint asrLen, byte[] vad, nuint vadLen, byte[] err, nuint errLen);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void tinyasr_free(IntPtr models);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void tinyasr_set_threads(IntPtr models, uint n);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern IntPtr tinyasr_session_new(IntPtr models, [MarshalAs(UnmanagedType.LPUTF8Str)] string lang, IntPtr clock, uint beam, int lowCpu, byte[] err, nuint errLen);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern unsafe IntPtr tinyasr_session_push(IntPtr session, float* pcm, nuint n);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern IntPtr tinyasr_session_finish(IntPtr session);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void tinyasr_session_free(IntPtr session);
}
