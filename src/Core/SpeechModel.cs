// The speech models the app can download and run.
//
// v3 comes as encoder, decoder and joint, and the RNN-T loop runs in Recognizer.
// v4 comes as an encoder that outputs the projections of two heads and advance.onnx
// that does the greedy decoding itself.

namespace GigaPisar.Core;

public sealed class SpeechModel
{
    public required string Id { get; init; }        // the stored choice
    public required string Name { get; init; }      // the prefix of its files
    public required string Title { get; init; }
    public required string Url { get; init; }
    public required int Megabytes { get; init; }    // of the archive
    /// <summary>The files inside the archive; the archive may be repacked, the files must not change.</summary>
    public required IReadOnlyDictionary<string, string> Sha256 { get; init; }

    public bool IsV4 => Id == "v4";
    public bool IsTiny => Id == "tiny";
    public string Config => IsTiny ? "tinyasr_en-ru-uk.tzf" : Name + ".yaml";
    public string TokenizerFile => Name + (IsV4 ? "_e2e_tokenizer.model" : "_tokenizer.model");

    /// <summary>With one file missing the model is not there at all.</summary>
    public bool ExistsIn(string dir) =>
        File.Exists(Path.Combine(dir, Config)) && Sha256.Keys.All(f => File.Exists(Path.Combine(dir, f)));

    public static readonly SpeechModel V4 = new()
    {
        Id = "v4", Name = "v4_rnnt", Title = "GigaAM v4", Megabytes = 164,
        Url = "https://github.com/moznoazachem/giga-pisar-cli/releases/download/v1.1/gigaam-v4-onnx-int8.tar.gz",
        Sha256 = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["v4_rnnt_encoder.onnx"] = "5eee7bfcdd08217495453f9fee1b754bc3fbc4c60ae3eec3bf678cbf1d4beaa5",
            ["v4_rnnt_advance.onnx"] = "43649577e02d8141d633e225c14479d603c42ccdf7eb6ce846af37eaebe2d7cc",
            ["v4_rnnt_e2e_tokenizer.model"] = "f547bcb38e071694ef1ddb25d9d40c86b4ab88cd0b16ab9fd52f27dd52c48e39",
        },
    };

    public static readonly SpeechModel V3 = new()
    {
        Id = "v3", Name = "v3_e2e_rnnt", Title = "GigaAM v3", Megabytes = 204,
        Url = "https://github.com/moznoazachem/giga-pisar-cli/releases/download/v1.0/gigaam-v3-onnx-int8.tar.gz",
        Sha256 = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["v3_e2e_rnnt_encoder.onnx"] = "dbea5c6158413e34b3707b99b65ec394c63cbd32da4164311f86dd65f86563d6",
            ["v3_e2e_rnnt_decoder.onnx"] = "a0f27fd86246d57cbe2c7138f3355591fd039e3e1015fd4ff2fd2d3d2d4d319d",
            ["v3_e2e_rnnt_joint.onnx"] = "8bf573aca80d99ca4226aa0f9d43398998280ec505705955b5c6d92238b3e6d5",
            ["v3_e2e_rnnt_tokenizer.model"] = "828c12c991019eef952a960661f25a92d6ad279591e2ea466b4aeddf1d20a18a",
        },
    };

    /// <summary>By Telegram: the words show while the person speaks. <see cref="Config"/> is the model itself.</summary>
    public static readonly SpeechModel Tiny = new()
    {
        Id = "tiny", Name = "tinyasr", Title = "TinyASR (Telegram)", Megabytes = 34,
        Url = "https://github.com/moznoazachem/giga-pisar-cli/releases/download/tinyasr-1/tinyasr-en-ru-uk.tar.gz",
        Sha256 = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["tinyasr_vad.onnx"] = "f6f4407b41e05e277e7f5cfd9b9ae957b1dfe763c6076a934734c0b448e09b31",
            ["tinyasr_en-ru-uk.tzf"] = "78ab8bfdf294829dcc804ec9403283bb9ce4e69483ea59812c49ea5934b7ee69",
        },
    };

    public static readonly IReadOnlyList<SpeechModel> All = [V4, V3, Tiny];

    public static SpeechModel? ById(string? id) => All.FirstOrDefault(m => m.Id == id);

    /// <summary>
    /// The models that lie in <paramref name="dir"/> whole, the one to use first. Nobody is moved to v4
    /// behind their back: until a person picks it, v3 is used wherever it lies. A fresh install downloads
    /// v4 alone and so runs it.
    /// </summary>
    public static IReadOnlyList<SpeechModel> Present(string dir, string? chosen)
    {
        SpeechModel[] order = chosen == Tiny.Id ? [Tiny, V4, V3] : chosen == V4.Id ? [V4, V3] : [V3, V4];
        return order.Where(m => m.ExistsIn(dir)).ToList();
    }
}
