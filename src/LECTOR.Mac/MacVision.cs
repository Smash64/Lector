using System.Runtime.InteropServices;

namespace Lector.App;

internal static class MacVision
{
    private static readonly Lazy<nint> Vision = new(() =>
        NativeLibrary.Load("/System/Library/Frameworks/Vision.framework/Vision"));

    internal static Task<string> RecognizeAsync(byte[] png, string? language) =>
        Task.Run(() => Recognize(png, language));

    private static unsafe string Recognize(byte[] png, string? language)
    {
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException();
        _ = Vision.Value;
        using var pool = new ObjC.Pool();
        var request = ObjC.Send(ObjC.Send(ObjC.Class("VNRecognizeTextRequest"), "alloc"), "init");
        if (request == 0) throw new IOException("Apple Vision could not start.");
        nint handler = 0;
        try
        {
            ObjC.Send(request, "setRecognitionLevel:", 0);
            if (string.IsNullOrWhiteSpace(language))
                ObjC.Send(request, "setAutomaticallyDetectsLanguage:", 1);
            else
                ObjC.Send(request, "setRecognitionLanguages:", ArrayOf(ObjC.String(language)));

            nint data;
            fixed (byte* start = png)
                data = ObjC.Send(ObjC.Class("NSData"), "dataWithBytes:length:", (nint)start, png.Length);
            handler = ObjC.Send(ObjC.Send(ObjC.Class("VNImageRequestHandler"), "alloc"),
                "initWithData:options:", data, ObjC.Send(ObjC.Class("NSDictionary"), "dictionary"));
            nint error = 0;
            if (handler == 0 || (byte)ObjC.Send(handler, "performRequests:error:", ArrayOf(request), (nint)(&error)) == 0)
                throw new IOException(ObjC.StringValue(ObjC.Send(error, "localizedDescription")) ?? "Apple Vision OCR failed.");

            var observations = ObjC.Send(request, "results");
            var count = (int)ObjC.Send(observations, "count");
            var lines = new List<string>(count);
            for (var i = 0; i < count; i++)
            {
                var observation = ObjC.Send(observations, "objectAtIndex:", i);
                var candidates = ObjC.Send(observation, "topCandidates:", 1);
                var text = ObjC.StringValue(ObjC.Send(ObjC.Send(candidates, "firstObject"), "string"));
                if (!string.IsNullOrWhiteSpace(text)) lines.Add(text);
            }
            return string.Join(Environment.NewLine, lines);
        }
        finally
        {
            ObjC.Send(handler, "release");
            ObjC.Send(request, "release");
        }
    }

    private static nint ArrayOf(nint value) => ObjC.Send(ObjC.Class("NSArray"), "arrayWithObject:", value);
}
