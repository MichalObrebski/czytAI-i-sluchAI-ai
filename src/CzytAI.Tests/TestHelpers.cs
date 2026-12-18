using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Data.Sqlite;

namespace CzytAI.Tests;

internal sealed class TempDirectoryScope : IDisposable {
    public TempDirectoryScope() {
        RootPath = Path.Combine(Path.GetTempPath(), "CzytAI_Tests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(RootPath);
    }

    public string RootPath { get; }

    public string FilePath(string relativeName) => Path.Combine(RootPath, relativeName);

    public void Dispose() {
        SqliteConnection.ClearAllPools();
        try {
            if (Directory.Exists(RootPath)) {
                Directory.Delete(RootPath, recursive: true);
            }
        }
        catch {
            // Best-effort cleanup in case Windows holds a transient file handle.
        }
    }
}

internal static class TestPortAllocator {
    public static int ReserveUnusedLoopbackPort() {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}

internal static class TestWaiter {
    public static async Task WaitUntilAsync(
        Func<bool> condition,
        TimeSpan? timeout = null,
        string? failureMessage = null) {
        TimeSpan maxWait = timeout ?? TimeSpan.FromSeconds(5);
        DateTime deadline = DateTime.UtcNow + maxWait;
        while (!condition()) {
            if (DateTime.UtcNow >= deadline) {
                throw new TimeoutException(failureMessage ?? $"Condition was not met within {maxWait.TotalSeconds:0.#}s.");
            }

            await Task.Delay(15);
        }
    }

    public static async Task<T> WithTimeoutAsync<T>(Task<T> task, TimeSpan? timeout = null) {
        TimeSpan maxWait = timeout ?? TimeSpan.FromSeconds(5);
        return await task.WaitAsync(maxWait);
    }

    public static async Task WithTimeoutAsync(Task task, TimeSpan? timeout = null) {
        TimeSpan maxWait = timeout ?? TimeSpan.FromSeconds(5);
        await task.WaitAsync(maxWait);
    }
}

internal static class MinimalPdfFactory {
    public static string WritePdf(string path, params string[] pageTexts) {
        if (pageTexts.Length == 0) {
            pageTexts = ["Sample PDF page 1"];
        }

        // Object layout:
        // 1: Catalog
        // 2: Pages
        // 3: Font (/F1 Helvetica)
        // For each page i (0..N-1):
        //   pageObjId = 4 + i * 2
        //   contentObjId = 5 + i * 2
        int pageCount = pageTexts.Length;
        var objects = new List<(int Id, string Body)>();

        var kidsBuilder = new StringBuilder();
        for (int i = 0; i < pageCount; i++) {
            int pageObjId = 4 + (i * 2);
            kidsBuilder.Append(CultureInfo.InvariantCulture, $"{pageObjId} 0 R ");
        }

        objects.Add((1, "<< /Type /Catalog /Pages 2 0 R >>"));
        objects.Add((2, $"<< /Type /Pages /Kids [ {kidsBuilder}] /Count {pageCount} >>"));
        objects.Add((3, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>"));

        for (int i = 0; i < pageCount; i++) {
            int pageObjId = 4 + (i * 2);
            int contentObjId = 5 + (i * 2);
            string escaped = EscapePdfString(pageTexts[i]);
            string streamContent = $"BT /F1 12 Tf 72 720 Td ({escaped}) Tj ET\n";
            int streamLength = Encoding.ASCII.GetByteCount(streamContent);

            objects.Add((pageObjId,
                $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 3 0 R >> >> /Contents {contentObjId} 0 R >>"));
            objects.Add((contentObjId,
                $"<< /Length {streamLength} >>\nstream\n{streamContent}endstream"));
        }

        using var ms = new MemoryStream();
        WriteAscii(ms, "%PDF-1.4\n");

        var offsets = new long[objects.Count + 1];
        foreach ((int id, string body) in objects) {
            offsets[id] = ms.Position;
            WriteAscii(ms, $"{id} 0 obj\n{body}\nendobj\n");
        }

        long xrefOffset = ms.Position;
        WriteAscii(ms, $"xref\n0 {objects.Count + 1}\n");
        WriteAscii(ms, "0000000000 65535 f \n");
        for (int id = 1; id <= objects.Count; id++) {
            WriteAscii(ms, $"{offsets[id]:D10} 00000 n \n");
        }

        WriteAscii(ms, $"trailer\n<< /Size {objects.Count + 1} /Root 1 0 R >>\nstartxref\n{xrefOffset}\n%%EOF\n");

        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) {
            Directory.CreateDirectory(dir);
        }

        File.WriteAllBytes(path, ms.ToArray());
        return path;
    }

    private static string EscapePdfString(string text) =>
        text.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("(", "\\(", StringComparison.Ordinal)
            .Replace(")", "\\)", StringComparison.Ordinal);

    private static void WriteAscii(Stream stream, string text) {
        byte[] bytes = Encoding.ASCII.GetBytes(text);
        stream.Write(bytes, 0, bytes.Length);
    }
}
