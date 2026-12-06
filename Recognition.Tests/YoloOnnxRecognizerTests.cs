using Recognition.Core;
using Recognition.Infrastructure;
using Xunit;

namespace Recognition.Tests;

public sealed class YoloOnnxRecognizerTests
{
    // 2 クラス・8 候補の出力（[1, 6, 8]）。列が候補で、4 番目以降は確信度 0。
    private const int Anchors = 8;
    private static readonly float[] ChannelsFirst = Build(
    [
        [100f, 300f, 500f], // cx
        [200f, 320f, 200f], // cy
        [40f, 80f, 20f],    // w
        [40f, 60f, 20f],    // h
        [0.9f, 0.1f, 0.3f], // クラス 0
        [0.2f, 0.7f, 0.95f] // クラス 1
    ]);

    private static float[] Build(float[][] rows)
    {
        var data = new float[rows.Length * Anchors];
        for (var channel = 0; channel < rows.Length; channel++)
        {
            rows[channel].CopyTo(data, channel * Anchors);
        }

        return data;
    }

    [Fact]
    public void FindBestRestrictsToClassAndMapsBackThroughLetterbox()
    {
        // 1280x640 の画像を 640 へ縮小すると倍率 0.5、上下に 160 の余白。
        var letterbox = YoloOnnxRecognizer.Letterbox.For(1280, 640, 640);
        Assert.Equal((0.5, 640, 320, 0, 160), (letterbox.Scale, letterbox.ScaledWidth, letterbox.ScaledHeight, letterbox.PadX, letterbox.PadY));

        var best = YoloOnnxRecognizer.FindBest(ChannelsFirst, 6, Anchors, 0, letterbox, 1280, 640);

        Assert.NotNull(best);
        Assert.Equal(0, best.ClassIndex);
        Assert.Equal(0.9, best.Score, 5);
        Assert.Equal(new RoiArea(160, 40, 80, 80), best.Region);
    }

    [Fact]
    public void FindBestAcceptsAnyClassAndTransposedOutput()
    {
        var transposed = new float[ChannelsFirst.Length];
        for (var channel = 0; channel < 6; channel++)
        {
            for (var anchor = 0; anchor < Anchors; anchor++)
            {
                transposed[anchor * 6 + channel] = ChannelsFirst[channel * Anchors + anchor];
            }
        }

        var letterbox = YoloOnnxRecognizer.Letterbox.For(640, 640, 640);
        var fromFirst = YoloOnnxRecognizer.FindBest(ChannelsFirst, 6, Anchors, -1, letterbox, 640, 640);
        var fromTransposed = YoloOnnxRecognizer.FindBest(transposed, Anchors, 6, -1, letterbox, 640, 640);

        Assert.NotNull(fromFirst);
        Assert.Equal(1, fromFirst.ClassIndex);
        Assert.Equal(0.95, fromFirst.Score, 5);
        Assert.Equal(new RoiArea(490, 190, 20, 20), fromFirst.Region);
        Assert.Equal(fromFirst, fromTransposed);
    }

    [Fact]
    public void FindBestReturnsNullForUnknownClass()
    {
        var letterbox = YoloOnnxRecognizer.Letterbox.For(640, 640, 640);

        Assert.Null(YoloOnnxRecognizer.FindBest(ChannelsFirst, 6, Anchors, 2, letterbox, 640, 640));
    }

    [Fact]
    public void FactoryReturnsNotDetectedWhenModelIsMissing()
    {
        var factory = new YoloOnnxRecognitionFactory();
        using var method = factory.Create(new Dictionary<string, string> { ["ModelPath"] = @"C:\missing\model.onnx" });

        var match = method.Evaluate(new RecognitionFrame(new byte[4 * 4 * 3], 4, 4, 12, FramePixelFormat.Bgr24, DateTimeOffset.Now));

        Assert.False(match.IsDetected);
        Assert.Equal("model-missing", match.Label);
    }
}
