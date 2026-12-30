using SpawnDev.ILGPU.ML.Preprocessing;

namespace SpawnDev.AI.Server.Json;

/// <summary>Holds a generation of SpawnDev.ILGPU.ML to an <see cref="AnswerForm"/>.</summary>
internal sealed class FormConstraint(AnswerForm form) : TokenConstraint
{
    public override bool Fits(int token) => form.Fits(token);
    public override void Add(int token) => form.Add(token);
    public override void LeaveOut(Span<float> logits) => form.LeaveOut(logits);
}
