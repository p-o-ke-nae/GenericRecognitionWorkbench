using System.Runtime.InteropServices;
using OpenCvSharp;
using OpenCvSharp.Dnn;
using Recognition.Core;

namespace Recognition.Infrastructure;

internal sealed class YoloOnnxRecognizer : IRecognitionMethod
{
    private readonly Net net;
    private readonly object netLock = new();
    private readonly int classIndex;
    private readonly double threshold;
    private readonly int inputSize;
    private readonly RoiArea searchRoi;

    public YoloOnnxRecognizer(string modelPath, int classIndex, double threshold, int inputSize, RoiArea searchRoi)
    {
        net = CvDnn.ReadNetFromOnnx(modelPath)
            ?? throw new InvalidOperationException($"ONNX model '{modelPath}' could not be loaded.");
        if (net.Empty())
        {
            net.Dispose();
            throw new InvalidOperationException($"ONNX model '{modelPath}' could not be loaded.");
        }

        this.classIndex = classIndex;
        this.threshold = threshold;
        this.inputSize = Math.Clamp(inputSize, 32, 4096) / 32 * 32;
        this.searchRoi = searchRoi;
    }

    public RecognitionMatch Evaluate(RecognitionFrame frame)
    {
        using var mat = OpenCvFrameConversion.ToMat(frame);
        using var searchArea = OpenCvFrameConversion.Crop(mat, searchRoi);
        if (searchArea.Empty())
        {
            return new RecognitionMatch(false, 0d, "yolo-empty");
        }

        using var bgr = ToBgr(searchArea);
        var letterbox = Letterbox.For(bgr.Width, bgr.Height, inputSize);
        using var resized = new Mat();
        Cv2.Resize(bgr, resized, new Size(letterbox.ScaledWidth, letterbox.ScaledHeight), interpolation: InterpolationFlags.Linear);
        using var padded = new Mat();
        Cv2.CopyMakeBorder(
            resized,
            padded,
            letterbox.PadY,
            inputSize - letterbox.ScaledHeight - letterbox.PadY,
            letterbox.PadX,
            inputSize - letterbox.ScaledWidth - letterbox.PadX,
            BorderTypes.Constant,
            new Scalar(114, 114, 114));
        using var blob = CvDnn.BlobFromImage(padded, 1d / 255d, new Size(inputSize, inputSize), new Scalar(), swapRB: true, crop: false);

        float[] data;
        int dim1;
        int dim2;
        lock (netLock)
        {
            net.SetInput(blob);
            using var output = net.Forward();
            if (output.Dims != 3)
            {
                throw new InvalidOperationException($"Unexpected YOLO output rank {output.Dims}. YOLOv8 or later output [1, 4 + classes, anchors] is required.");
            }

            dim1 = output.Size(1);
            dim2 = output.Size(2);
            data = new float[dim1 * dim2];
            using var continuous = output.IsContinuous() ? output : output.Clone();
            Marshal.Copy(continuous.Data, data, 0, data.Length);
        }

        var offsetX = searchRoi.IsEmpty ? 0 : searchRoi.X;
        var offsetY = searchRoi.IsEmpty ? 0 : searchRoi.Y;
        var best = FindBest(data, dim1, dim2, classIndex, letterbox, bgr.Width, bgr.Height);
        if (best is null)
        {
            return new RecognitionMatch(false, 0d, "yolo-none");
        }

        var region = new RoiArea(best.Region.X + offsetX, best.Region.Y + offsetY, best.Region.Width, best.Region.Height);
        return new RecognitionMatch(best.Score >= threshold, best.Score, $"yolo:{best.ClassIndex}", region);
    }

    public void Dispose()
    {
        net.Dispose();
    }

    // YOLOv8 以降の出力は [1, 4 + クラス数, 候補数]（cx, cy, w, h, 各クラスの確信度）。転置済みの [1, 候補数, 4 + クラス数] も受け付ける。
    internal static Detection? FindBest(float[] data, int dim1, int dim2, int classIndex, Letterbox letterbox, int imageWidth, int imageHeight)
    {
        var channelsFirst = dim1 <= dim2;
        var channels = channelsFirst ? dim1 : dim2;
        var anchors = channelsFirst ? dim2 : dim1;
        var classes = channels - 4;
        if (classes <= 0 || classIndex >= classes)
        {
            return null;
        }

        float Value(int channel, int anchor) => channelsFirst ? data[channel * anchors + anchor] : data[anchor * channels + channel];

        Detection? best = null;
        for (var anchor = 0; anchor < anchors; anchor++)
        {
            var bestClass = -1;
            var bestScore = float.MinValue;
            if (classIndex >= 0)
            {
                bestClass = classIndex;
                bestScore = Value(4 + classIndex, anchor);
            }
            else
            {
                for (var c = 0; c < classes; c++)
                {
                    var score = Value(4 + c, anchor);
                    if (score > bestScore)
                    {
                        bestScore = score;
                        bestClass = c;
                    }
                }
            }

            if (best is not null && bestScore <= best.Score)
            {
                continue;
            }

            var cx = (Value(0, anchor) - letterbox.PadX) / letterbox.Scale;
            var cy = (Value(1, anchor) - letterbox.PadY) / letterbox.Scale;
            var w = Value(2, anchor) / letterbox.Scale;
            var h = Value(3, anchor) / letterbox.Scale;
            var left = (int)Math.Round(Math.Clamp(cx - w / 2, 0, imageWidth));
            var top = (int)Math.Round(Math.Clamp(cy - h / 2, 0, imageHeight));
            var right = (int)Math.Round(Math.Clamp(cx + w / 2, 0, imageWidth));
            var bottom = (int)Math.Round(Math.Clamp(cy + h / 2, 0, imageHeight));
            best = new Detection(bestClass, bestScore, new RoiArea(left, top, Math.Max(0, right - left), Math.Max(0, bottom - top)));
        }

        return best;
    }

    private static Mat ToBgr(Mat source)
    {
        var bgr = new Mat();
        switch (source.Channels())
        {
            case 1:
                Cv2.CvtColor(source, bgr, ColorConversionCodes.GRAY2BGR);
                break;
            case 4:
                Cv2.CvtColor(source, bgr, ColorConversionCodes.BGRA2BGR);
                break;
            default:
                source.CopyTo(bgr);
                break;
        }

        return bgr;
    }

    internal sealed record Detection(int ClassIndex, double Score, RoiArea Region);

    internal readonly record struct Letterbox(double Scale, int ScaledWidth, int ScaledHeight, int PadX, int PadY)
    {
        public static Letterbox For(int width, int height, int inputSize)
        {
            var scale = Math.Min((double)inputSize / width, (double)inputSize / height);
            var scaledWidth = Math.Max(1, (int)Math.Round(width * scale));
            var scaledHeight = Math.Max(1, (int)Math.Round(height * scale));
            return new Letterbox(scale, scaledWidth, scaledHeight, (inputSize - scaledWidth) / 2, (inputSize - scaledHeight) / 2);
        }
    }
}
