using Recognition.Core;

namespace Recognition.Infrastructure;

public sealed class YoloOnnxRecognitionFactory : IRecognitionMethodFactory
{
    public ComponentDescriptor Descriptor { get; } = new(
        "builtin.recognition.yolo-onnx",
        "Object Detection (YOLO ONNX)",
        "Detects an object with a YOLOv8-or-later ONNX model through OpenCV DNN.",
        [
            new ParameterDefinition("ModelPath", "ONNX Model", ParameterValueKind.FilePath, ""),
            new ParameterDefinition("ClassIndex", "Class Index", ParameterValueKind.Integer, "-1", "Use -1 to accept any class.", Minimum: -1, Step: 1),
            new ParameterDefinition("Threshold", "Confidence Threshold", ParameterValueKind.Decimal, "0.5", Minimum: 0, Maximum: 1, Step: 0.01),
            new ParameterDefinition("InputSize", "Input Size", ParameterValueKind.Integer, "640", Minimum: 32, Maximum: 4096, Step: 32),
            new ParameterDefinition("SearchX", "Search X", ParameterValueKind.Integer, "0", Step: 10),
            new ParameterDefinition("SearchY", "Search Y", ParameterValueKind.Integer, "0", Step: 10),
            new ParameterDefinition("SearchWidth", "Search Width", ParameterValueKind.Integer, "0", Step: 10),
            new ParameterDefinition("SearchHeight", "Search Height", ParameterValueKind.Integer, "0", Step: 10)
        ]);

    public IRecognitionMethod Create(IReadOnlyDictionary<string, string> parameters)
    {
        var modelPath = parameters.GetString("ModelPath");
        if (string.IsNullOrWhiteSpace(modelPath) || !File.Exists(modelPath))
        {
            return new MissingModelRecognitionMethod();
        }

        return new YoloOnnxRecognizer(
            modelPath,
            parameters.GetInt32("ClassIndex", -1),
            parameters.GetDouble("Threshold", 0.5),
            parameters.GetInt32("InputSize", 640),
            parameters.GetRoi("Search"));
    }

    private sealed class MissingModelRecognitionMethod : IRecognitionMethod
    {
        public RecognitionMatch Evaluate(RecognitionFrame frame)
        {
            return new RecognitionMatch(false, 0d, "model-missing");
        }

        public void Dispose()
        {
        }
    }
}
