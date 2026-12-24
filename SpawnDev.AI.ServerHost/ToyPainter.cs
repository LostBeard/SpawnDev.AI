using System.Text;

/// <summary>
/// A picture model of a few kilobytes with the files and shapes of SD-Turbo. It really runs through <c>ImageGenerationPipeline</c>, and what it draws is a mosaic whose colours come from the
/// words and whose pattern comes from the seed. For checks on machines that have no room for a real one.
/// </summary>
internal static class ToyPainter
{
    public const string Repo = "toy/painter";

    /// <summary>The files of the repository by name.</summary>
    public static IReadOnlyDictionary<string, byte[]> Files { get; } = new Dictionary<string, byte[]>
    {
        ["tokenizer/vocab.json"] = Encoding.UTF8.GetBytes("{" + string.Join(",", Enumerable.Range('a', 26).SelectMany(c => new[] { $"\"{(char)c}\":{c}", $"\"{(char)c}</w>\":{c + 1000}" })) + "}"),
        ["tokenizer/merges.txt"] = "#version: 0.2\n"u8.ToArray(),
        // Each word becomes a number, spread over 1,024 waves.
        ["text_encoder/model.onnx"] = Model("text_encoder", [Value("input_ids", 1, 77)], Value("last_hidden_state", 1, 77, 1024),
            [Floats("waves", [1, 1024], i => MathF.Sin(i * 0.37f) * 0.002f), Numbers("axis", 2)],
            [Node("Unsqueeze", "words", "input_ids", "axis"), Node("MatMul", "last_hidden_state", "words", "waves")]),
        // What it takes for noise is the noise, less some colour that the words choose.
        ["unet/model.onnx"] = Model("unet", [Value("sample", 1, 4, 64, 64), Value("timestep", 1), Value("encoder_hidden_states", 1, 77, 1024)], Value("out_sample", 1, 4, 64, 64),
            [Floats("mix", [1024, 4], i => MathF.Sin(i / 4 * 0.37f) * (i % 4 + 1) * 0.004f), Floats("most", [1], _ => 0.95f), Floats("little", [1], _ => 0.12f), Floats("least", [1], _ => 1e-6f), Numbers("shape", 1, 4, 1, 1)],
            [
                NodeWith("ReduceMean", "mean", ["encoder_hidden_states"], ("axes", new[] { 1L }), ("keepdims", 1L)), Node("MatMul", "four", "mean", "mix"), Node("Reshape", "colour", "four", "shape"), Node("Sin", "wave", "colour"),
                Node("Mul", "tint", "wave", "little"), Node("Mul", "noise", "sample", "most"), Node("Mul", "time", "timestep", "least"), Node("Add", "both", "noise", "tint"), Node("Add", "out_sample", "both", "time"),
            ]),
        ["vae_decoder/model.onnx"] = Model("vae_decoder", [Value("latent_sample", 1, 4, 64, 64)], Value("sample", 1, 3, 512, 512),
            [Floats("colours", [3, 4, 1, 1], i => i / 4 == i % 4 ? 0.2f : i % 4 == 3 ? 0.05f : 0), Floats("scales", [4], i => i < 2 ? 1 : 8), Floats("roi", [0], _ => 0)],
            [NodeWith("Conv", "rgb", ["latent_sample", "colours"], ("kernel_shape", new[] { 1L, 1L })), Node("Tanh", "soft", "rgb"), NodeWith("Resize", "sample", ["soft", "roi", "scales"], ("mode", "nearest"), ("coordinate_transformation_mode", "asymmetric"), ("nearest_mode", "floor"))]),
    };

    // The little of ONNX's protobuf that this takes: https://github.com/onnx/onnx/blob/main/onnx/onnx.proto
    private static byte[] Model(string name, byte[][] inputs, byte[] output, byte[][] constants, byte[][] nodes)
        => [.. Number(1, 8), .. Part(7, [.. nodes.SelectMany(n => Part(1, n)), .. Text(2, name), .. constants.SelectMany(c => Part(5, c)), .. inputs.SelectMany(i => Part(11, i)), .. Part(12, output)]), .. Part(8, [.. Text(1, ""), .. Number(2, 17)])];

    private static byte[] Node(string op, string output, params string[] inputs) => NodeWith(op, output, inputs);

    private static byte[] NodeWith(string op, string output, string[] inputs, params (string Name, object Value)[] settings)
        => [.. inputs.SelectMany(i => Text(1, i)), .. Text(2, output), .. Text(3, output), .. Text(4, op), .. settings.SelectMany(s => Part(5, [.. Text(1, s.Name), .. Setting(s.Value)]))];

    private static byte[] Setting(object value) => value switch
    {
        long one => [.. Number(3, one), .. Number(20, 2)],
        string text => [.. Text(4, text), .. Number(20, 3)],
        long[] many => [.. many.SelectMany(m => Number(8, m)), .. Number(20, 7)],
        _ => throw new NotSupportedException(),
    };

    private static byte[] Value(string name, params long[] shape) => [.. Text(1, name), .. Part(2, Part(1, [.. Number(1, 1), .. Part(2, [.. shape.SelectMany(d => Part(1, Number(1, d)))])]))];

    private static byte[] Floats(string name, long[] shape, Func<int, float> at)
        => [.. shape.SelectMany(d => Number(1, d)), .. Number(2, 1), .. Text(8, name), .. Part(9, [.. Enumerable.Range(0, (int)shape.Aggregate(1L, (a, b) => a * b)).SelectMany(i => BitConverter.GetBytes(at(i)))])];

    private static byte[] Numbers(string name, params long[] values) => [.. Number(1, values.Length), .. Number(2, 7), .. Text(8, name), .. Part(9, [.. values.SelectMany(BitConverter.GetBytes)])];

    private static byte[] Text(int field, string text) => Part(field, Encoding.UTF8.GetBytes(text));
    private static byte[] Part(int field, byte[] bytes) => [.. Varint(field << 3 | 2), .. Varint(bytes.Length), .. bytes];
    private static byte[] Number(int field, long value) => [.. Varint(field << 3), .. Varint(value)];

    private static IEnumerable<byte> Varint(long value)
    {
        var rest = (ulong)value;
        for (; rest > 127; rest >>= 7) yield return (byte)(rest | 128);
        yield return (byte)rest;
    }
}
