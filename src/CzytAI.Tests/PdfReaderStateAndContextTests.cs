using System.IO;
using System.Text.Json;
using CzytAI.Contracts.Environment;
using CzytAI.Contracts.Ipc;
using CzytAI.PdfReader.Models;
using CzytAI.PdfReader.Services;
using CzytAI.PdfReader.Tools;
using Xunit;

namespace CzytAI.Tests;

public sealed class PdfReaderStateAndContextTests {
    [Fact]
    public void PdfReaderStateService_PersistsPdfReaderStateWithLookaheadAndThemeIndependently() {
        using var temp = new TempDirectoryScope();
        var service = new PdfReaderStateService(temp.RootPath);

        Assert.EndsWith("pdfreader_state.json", service.StateFilePath, StringComparison.OrdinalIgnoreCase);

        // Missing file returns defaults
        PdfReaderState initial = service.Load();
        Assert.False(initial.IsDarkTheme);
        Assert.Null(initial.PageWindowSize);

        // Save lookahead window (3p -> 5p), theme, and recent file
        var state = new PdfReaderState {
            IsDarkTheme = true,
            IsNightReadingMode = true,
            PageWindowSize = 3,
            IsSinglePageMode = true
        };
        string samplePdf = temp.FilePath("sample.pdf");
        service.RecordOpenedFile(state, samplePdf, pageIndex: 4, zoom: 1.5);
        service.Save(state);

        Assert.True(File.Exists(service.StateFilePath));

        PdfReaderState reloaded = service.Load();
        Assert.True(reloaded.IsDarkTheme);
        Assert.True(reloaded.IsNightReadingMode);
        Assert.Equal(3, reloaded.PageWindowSize);
        Assert.True(reloaded.IsSinglePageMode);

        RecentFileEntry? entry = service.FindRecentFile(reloaded, samplePdf);
        Assert.NotNull(entry);
        Assert.Equal(4, entry.LastPageIndex);
        Assert.Equal(1.5, entry.LastZoom);

        // Corrupted JSON falls back cleanly without throwing
        File.WriteAllText(service.StateFilePath, "{ not valid json");
        PdfReaderState fallback = service.Load();
        Assert.False(fallback.IsDarkTheme);
        Assert.Empty(fallback.RecentFiles);
    }

    [Fact]
    public async Task PdfReaderEnvironment_ProducesFreshStartIncrementalNoneAndJumpUpdatesWithLookahead() {
        using var temp = new TempDirectoryScope();
        string pdfPath = MinimalPdfFactory.WritePdf(
            temp.FilePath("novel.pdf"),
            "Page 1 opening scene in Rome.",
            "Page 2 quiet courtyard.",
            "Page 3 lantern lit alley.",
            "Page 4 sudden ambush!",
            "Page 5 escape across rooftops.");

        using var pdfService = new PdfDocumentService();
        Assert.Equal(PdfOpenStatus.Success, pdfService.Open(pdfPath).Status);

        var context = new PdfReadingContext(pdfService, initialWindowSize: 3);
        var tool = new ReadPdfPagesTool(context);
        using var env = new PdfReaderEnvironment(context, tool);

        var changedSignals = new List<EnvContextChangedParams>();
        env.ContextChanged += sig => changedSignals.Add(sig);

        // 1. Open document on page 0 (p. 1) with lookahead 3 -> FreshStart covering p. 1-3
        context.NotifyDocumentLoaded(pdfPath, pdfService.PageCount, 0, "Roman Novel", "Author");
        Assert.Single(changedSignals);
        Assert.True(changedSignals[0].StartsNewContext);

        EnvironmentUpdate fresh = await env.PrepareUpdateAsync(new EnvPrepareUpdateParams(ForceFreshStart: false));
        Assert.Equal(EnvironmentUpdateKind.FreshStart, fresh.Kind);
        Assert.Equal("p. 1", fresh.CurrentLocationLabel);
        Assert.Equal("p. 1-3", fresh.WindowLabel);
        Assert.Equal(3, fresh.WindowSize);
        Assert.Contains("Page 1 opening scene", fresh.ContentText);
        Assert.Contains("Page 3 lantern lit alley", fresh.ContentText);

        // 2. Turn to page 1 (p. 2) -> window p. 2-4 brings p. 4 as (NEW) -> Incremental
        context.NotifyPageChanged(1, isExplicitJump: false);
        Assert.False(changedSignals[^1].StartsNewContext);

        EnvironmentUpdate inc = await env.PrepareUpdateAsync(new EnvPrepareUpdateParams(ForceFreshStart: false));
        Assert.Equal(EnvironmentUpdateKind.Incremental, inc.Kind);
        Assert.Equal("p. 2", inc.CurrentLocationLabel);
        Assert.Equal("p. 2-4", inc.WindowLabel);
        Assert.Equal("p. 4", inc.NewSegmentLabel);
        Assert.Contains("--- Page 4 (NEW) ---", inc.ContentText);
        Assert.Contains("Page 4 sudden ambush", inc.ContentText);

        // 3. Turn back to page 0 (p. 1) -> all pages already seen -> None
        context.NotifyPageChanged(0, isExplicitJump: false);
        EnvironmentUpdate none = await env.PrepareUpdateAsync(new EnvPrepareUpdateParams(ForceFreshStart: false));
        Assert.Equal(EnvironmentUpdateKind.None, none.Kind);

        // 4. Explicit jump to page 4 (p. 5) -> signal starts new context with FreshStartReason = "Jumped to a new section"
        context.NotifyPageChanged(4, isExplicitJump: true);
        Assert.True(changedSignals[^1].StartsNewContext);
        Assert.True(changedSignals[^1].IsExplicitJump);

        EnvironmentUpdate jump = await env.PrepareUpdateAsync(new EnvPrepareUpdateParams(ForceFreshStart: false));
        Assert.Equal(EnvironmentUpdateKind.FreshStart, jump.Kind);
        Assert.Equal("Jumped to a new section", jump.FreshStartReason);
        Assert.Equal("p. 5", jump.CurrentLocationLabel);
        Assert.Contains("Page 5 escape", jump.ContentText);

        // 5. Non-explicit jump of >= 2 pages (e.g. rapid scroll from p. 5 back to p. 2) -> FreshStart with IsJump=true
        context.NotifyPageChanged(1, isExplicitJump: false);
        EnvironmentUpdate scrollJump = await env.PrepareUpdateAsync(new EnvPrepareUpdateParams(ForceFreshStart: false));
        Assert.Equal(EnvironmentUpdateKind.FreshStart, scrollJump.Kind);
        Assert.True(scrollJump.IsJump);
        Assert.Equal("Jumped to a new section", scrollJump.FreshStartReason);

        // 6. ReadPdfPagesTool reads explicit range directly
        string toolText = await tool.ExecuteAsync(
            JsonDocument.Parse("""{"start_page":2,"page_count":1}""").RootElement,
            CancellationToken.None);
        Assert.Contains("Page 2 quiet courtyard", toolText);
    }
}
