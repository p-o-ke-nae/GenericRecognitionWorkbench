using Recognition.Core;

namespace Recognition.Infrastructure;

public sealed class IndraOcrEngineFactory : IOcrEngineFactory
{
    public ComponentDescriptor Descriptor { get; } = new(
        "builtin.ocr.indra-python",
        "Indra OCR (Python)",
        "Runs Indra OCR through a persistent Python worker. Japanese-only mode sends every line to the Japanese recognizer.",
        [
            new ParameterDefinition(IndraOcrEngine.ThreadsKey, "Threads", ParameterValueKind.Integer, "4", Minimum: 1, Maximum: 64, Step: 1),
            new ParameterDefinition(IndraOcrEngine.JapaneseOnlyKey, "Japanese only", ParameterValueKind.Boolean, "true")
        ]);

    public IOcrEngine Create(IReadOnlyDictionary<string, string> parameters)
    {
        return new IndraOcrEngine(parameters);
    }
}
