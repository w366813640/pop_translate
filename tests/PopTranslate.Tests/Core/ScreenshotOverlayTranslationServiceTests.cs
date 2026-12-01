using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using PopTranslate.Core.Configuration;
using PopTranslate.Core.Contracts;
using PopTranslate.Core.DependencyInjection;
using PopTranslate.Core.Models;
using PopTranslate.Core.Ocr;
using PopTranslate.Core.Translation;
using Xunit;

namespace PopTranslate.Tests.Core;

public sealed class ScreenshotOverlayTranslationServiceTests
{
    [Fact]
    public async Task TranslateBlocksAsync_EmptyRegionsAndWhitespaceFallback_ReturnsFailureWithoutCallingOrchestrator()
    {
        var fakeOrchestrator = new RecordingTranslationOrchestrator(_ => "unused");
        var service = new ScreenshotOverlayTranslationService(fakeOrchestrator);

        var result = await service.TranslateBlocksAsync(
            rawRegions: [],
            fallbackFullText: "   ",
            imagePixelBounds: new ScreenRect(0, 0, 200, 100),
            sourceLanguage: LanguageCode.Auto,
            targetLanguage: LanguageCode.ChineseSimplified);

        Assert.False(result.IsSuccess);
        Assert.Empty(result.Blocks);
        Assert.Equal(0, fakeOrchestrator.CallCount);
    }

    [Fact]
    public void MapTranslatedTextToBlocks_PureCpuMapping_HandlesMultiBlockFallbackAndConciseDictionaryGlossWithZeroNetworkCalls()
    {
        var strictZeroCallOrchestrator = new RecordingTranslationOrchestrator(
            _ => throw new InvalidOperationException("MapTranslatedTextToBlocks must NEVER invoke ITranslationOrchestrator!"));
        IScreenshotOverlayTranslationService service = new ScreenshotOverlayTranslationService(strictZeroCallOrchestrator);

        // 1. Multi-block paragraph output maps 1-to-1 onto grouped OCR blocks with zero orchestrator calls
        var rawRegions = new[]
        {
            new OcrTextRegion("Screenshot overlay translation displays", new ScreenRect(20, 20, 320, 22)),
            new OcrTextRegion("translated text directly in place.", new ScreenRect(20, 48, 280, 22)),
            new OcrTextRegion("Confirm Action", new ScreenRect(20, 110, 150, 24)),
        };

        var multiResult = service.MapTranslatedTextToBlocks(
            rawRegions,
            fallbackFullText: null,
            imagePixelBounds: new ScreenRect(0, 0, 400, 160),
            translatedText: "截图贴图翻译会在原位置直接显示译文。\n\n确认操作",
            providerDisplayName: "Test OpenAI",
            detectedSourceLanguage: LanguageCode.English,
            targetLanguage: LanguageCode.ChineseSimplified);

        Assert.True(multiResult.IsSuccess);
        Assert.Equal(0, strictZeroCallOrchestrator.CallCount);
        Assert.Equal("Test OpenAI", multiResult.ProviderDisplayName);
        Assert.Equal(LanguageCode.English, multiResult.DetectedSourceLanguage);
        Assert.Equal(LanguageCode.ChineseSimplified, multiResult.TargetLanguage);
        Assert.Equal(2, multiResult.Blocks.Count);
        Assert.Equal("截图贴图翻译会在原位置直接显示译文。", multiResult.Blocks[0].TranslatedText);
        Assert.Equal(new ScreenRect(20, 20, 320, 50), multiResult.Blocks[0].Bounds);
        Assert.Equal("确认操作", multiResult.Blocks[1].TranslatedText);
        Assert.Equal(new ScreenRect(20, 110, 150, 24), multiResult.Blocks[1].Bounds);

        // 2. Empty rawRegions + Vision fallback text maps onto 6px-inset fallback block
        var fallbackResult = service.MapTranslatedTextToBlocks(
            rawRegions: [],
            fallbackFullText: "  Vision OCR paragraph  ",
            imagePixelBounds: new ScreenRect(10, 20, 300, 120),
            translatedText: "  视觉模型识别段落译文  ",
            providerDisplayName: "Vision Translator",
            detectedSourceLanguage: LanguageCode.English,
            targetLanguage: LanguageCode.ChineseSimplified);

        Assert.True(fallbackResult.IsSuccess);
        var fallbackBlock = Assert.Single(fallbackResult.Blocks);
        Assert.Equal("Vision OCR paragraph", fallbackBlock.SourceText);
        Assert.Equal("视觉模型识别段落译文", fallbackBlock.TranslatedText);
        Assert.Equal(new ScreenRect(16, 26, 288, 108), fallbackBlock.Bounds);

        // 3. Single-word lookup candidate with multi-line dictionary entry extracts concise primary gloss for compact overlay box
        const string dictionaryMarkdown = """
            1. **Phonetics**: UK /ˈset.ɪŋz/ | US /ˈset̬.ɪŋz/
            2. **POS & Meanings**: n. 设置；偏好设置；配置
            3. **Inflections**: plural of setting
            4. **Examples**:
            - Check your system settings. 检查你的系统设置。
            - Open privacy settings. 打开隐私设置。
            """;

        var dictResult = service.MapTranslatedTextToBlocks(
            rawRegions: [new OcrTextRegion("Settings", new ScreenRect(12, 14, 84, 24))],
            fallbackFullText: "Settings",
            imagePixelBounds: new ScreenRect(0, 0, 120, 52),
            translatedText: dictionaryMarkdown,
            providerDisplayName: "OpenAI Dict",
            detectedSourceLanguage: LanguageCode.English,
            targetLanguage: LanguageCode.ChineseSimplified);

        Assert.True(dictResult.IsSuccess);
        var dictBlock = Assert.Single(dictResult.Blocks);
        Assert.Equal("设置；偏好设置；配置", dictBlock.TranslatedText);
        Assert.DoesNotContain("Phonetics", dictBlock.TranslatedText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Examples", dictBlock.TranslatedText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\n", dictBlock.TranslatedText, StringComparison.Ordinal);

        // Multi-line bulleted POS & Meanings layout also extracts concise gloss cleanly
        const string bulletedDictionaryMarkdown = """
            **Phonetics**: UK /kənˈfɜːm/ | US /kənˈfɝːm/
            **POS & Meanings**:
            - v. 确认；证实
            - v. 批准
            **Examples**:
            - Please confirm your email. 请确认你的邮箱。
            """;

        var bulletedDictResult = service.MapTranslatedTextToBlocks(
            rawRegions: [new OcrTextRegion("Confirm", new ScreenRect(12, 14, 84, 24))],
            fallbackFullText: "Confirm",
            imagePixelBounds: new ScreenRect(0, 0, 120, 52),
            translatedText: bulletedDictionaryMarkdown,
            providerDisplayName: "OpenAI Dict",
            detectedSourceLanguage: LanguageCode.English,
            targetLanguage: LanguageCode.ChineseSimplified);

        Assert.True(bulletedDictResult.IsSuccess);
        Assert.Equal("确认；证实", Assert.Single(bulletedDictResult.Blocks).TranslatedText);

        // Non-dictionary multi-line prose block (not a word lookup candidate) keeps full trimmed translation
        var proseMultilineResult = service.MapTranslatedTextToBlocks(
            rawRegions: [new OcrTextRegion("Please review all configuration options before continuing.", new ScreenRect(10, 10, 360, 40))],
            fallbackFullText: null,
            imagePixelBounds: new ScreenRect(0, 0, 380, 60),
            translatedText: "继续操作前，\n请仔细检查所有配置选项。",
            providerDisplayName: "Test OpenAI",
            detectedSourceLanguage: LanguageCode.English,
            targetLanguage: LanguageCode.ChineseSimplified);

        Assert.True(proseMultilineResult.IsSuccess);
        Assert.Equal("继续操作前，\n请仔细检查所有配置选项。", Assert.Single(proseMultilineResult.Blocks).TranslatedText);

        // 4. Empty translatedText or empty regions+fallback returns clean failure
        var emptyTranslation = service.MapTranslatedTextToBlocks(
            rawRegions: [new OcrTextRegion("Settings", new ScreenRect(10, 10, 80, 24))],
            fallbackFullText: "Settings",
            imagePixelBounds: new ScreenRect(0, 0, 100, 44),
            translatedText: "   ",
            providerDisplayName: "Test OpenAI",
            detectedSourceLanguage: LanguageCode.English,
            targetLanguage: LanguageCode.ChineseSimplified);
        Assert.False(emptyTranslation.IsSuccess);
        Assert.Empty(emptyTranslation.Blocks);

        var emptySource = service.MapTranslatedTextToBlocks(
            rawRegions: [],
            fallbackFullText: "   ",
            imagePixelBounds: new ScreenRect(0, 0, 100, 44),
            translatedText: "设置",
            providerDisplayName: "Test OpenAI",
            detectedSourceLanguage: LanguageCode.English,
            targetLanguage: LanguageCode.ChineseSimplified);
        Assert.False(emptySource.IsSuccess);
        Assert.Empty(emptySource.Blocks);
        Assert.Equal(0, strictZeroCallOrchestrator.CallCount);
    }

    [Fact]
    public async Task TranslateBlocksAsync_EmptyRegionsWithVisionFallbackText_CreatesInsetSingleBlockAndClampsTinyBounds()
    {
        var fakeOrchestrator = new RecordingTranslationOrchestrator(req => $"译：{req.Text}");
        var service = new ScreenshotOverlayTranslationService(fakeOrchestrator);

        var normalResult = await service.TranslateBlocksAsync(
            rawRegions: [],
            fallbackFullText: "  Vision LLM recognized paragraph  ",
            imagePixelBounds: new ScreenRect(10, 20, 300, 120),
            sourceLanguage: LanguageCode.English,
            targetLanguage: LanguageCode.ChineseSimplified);

        Assert.True(normalResult.IsSuccess);
        Assert.Equal(1, fakeOrchestrator.CallCount);
        Assert.False(fakeOrchestrator.Requests[0].ApplyTextPreprocessing);
        Assert.Equal("Vision LLM recognized paragraph", fakeOrchestrator.Requests[0].Text);

        var block = Assert.Single(normalResult.Blocks);
        Assert.Equal("Vision LLM recognized paragraph", block.SourceText);
        Assert.Equal("译：Vision LLM recognized paragraph", block.TranslatedText);
        Assert.Equal(new ScreenRect(16, 26, 288, 108), block.Bounds);

        // Tiny 4x2 image bounds must still clamp to positive width >= 1 and height >= 1.
        var tinyResult = await service.TranslateBlocksAsync(
            rawRegions: [],
            fallbackFullText: "Hi",
            imagePixelBounds: new ScreenRect(0, 0, 4, 2),
            sourceLanguage: LanguageCode.English,
            targetLanguage: LanguageCode.ChineseSimplified);

        Assert.True(tinyResult.IsSuccess);
        var tinyBlock = Assert.Single(tinyResult.Blocks);
        Assert.True(tinyBlock.Bounds.Width >= 1);
        Assert.True(tinyBlock.Bounds.Height >= 1);
        Assert.True(tinyBlock.Bounds.Right <= 4);
        Assert.True(tinyBlock.Bounds.Bottom <= 2);
    }

    [Fact]
    public async Task TranslateBlocksAsync_SingleGroupedParagraph_SendsDirectTextWithoutBatchDelimiters()
    {
        var fakeOrchestrator = new RecordingTranslationOrchestrator(_ => "截图覆盖翻译可以在原位置直接显示译文。");
        var service = new ScreenshotOverlayTranslationService(fakeOrchestrator);

        var rawLines = new[]
        {
            new OcrTextRegion("Screenshot overlay translation displays", new ScreenRect(20, 20, 320, 22)),
            new OcrTextRegion("translated text directly in place.", new ScreenRect(20, 48, 280, 22)),
        };

        var result = await service.TranslateBlocksAsync(
            rawLines,
            fallbackFullText: null,
            imagePixelBounds: new ScreenRect(0, 0, 400, 120),
            sourceLanguage: LanguageCode.English,
            targetLanguage: LanguageCode.ChineseSimplified);

        Assert.True(result.IsSuccess);
        Assert.Equal(1, fakeOrchestrator.CallCount);
        Assert.DoesNotContain("[[#", fakeOrchestrator.Requests[0].Text, StringComparison.Ordinal);
        Assert.False(fakeOrchestrator.Requests[0].ApplyTextPreprocessing);

        var block = Assert.Single(result.Blocks);
        Assert.Equal("Screenshot overlay translation displays translated text directly in place.", block.SourceText);
        Assert.Equal("截图覆盖翻译可以在原位置直接显示译文。", block.TranslatedText);
        Assert.Equal(new ScreenRect(20, 20, 320, 50), block.Bounds);
    }

    [Fact]
    public async Task TranslateBlocksAsync_MultipleBlocks_UsesSingleBatchRequestAndMapsOneToOne()
    {
        var fakeOrchestrator = new RecordingTranslationOrchestrator(_ =>
            "[[#0]]\n常规设置\n\n[[#1]]\n快捷键设置\n\n[[#2]]\n保存更改");
        var service = new ScreenshotOverlayTranslationService(fakeOrchestrator);

        var rawRegions = new[]
        {
            new OcrTextRegion("General Settings", new ScreenRect(20, 20, 140, 22)),
            new OcrTextRegion("Hotkey Settings", new ScreenRect(20, 60, 136, 22)),
            new OcrTextRegion("Save Changes", new ScreenRect(20, 100, 120, 22)),
        };

        var result = await service.TranslateBlocksAsync(
            rawRegions,
            fallbackFullText: null,
            imagePixelBounds: new ScreenRect(0, 0, 300, 160),
            sourceLanguage: LanguageCode.English,
            targetLanguage: LanguageCode.ChineseSimplified);

        Assert.True(result.IsSuccess);
        Assert.Equal(1, fakeOrchestrator.CallCount);
        Assert.False(fakeOrchestrator.Requests[0].ApplyTextPreprocessing);
        Assert.Equal("Mock Translator", result.ProviderDisplayName);
        Assert.Equal(LanguageCode.English, result.DetectedSourceLanguage);
        Assert.Equal(LanguageCode.ChineseSimplified, result.TargetLanguage);

        Assert.Equal(3, result.Blocks.Count);
        Assert.Equal(new TranslatedOverlayBlock("General Settings", "常规设置", new ScreenRect(20, 20, 140, 22)), result.Blocks[0]);
        Assert.Equal(new TranslatedOverlayBlock("Hotkey Settings", "快捷键设置", new ScreenRect(20, 60, 136, 22)), result.Blocks[1]);
        Assert.Equal(new TranslatedOverlayBlock("Save Changes", "保存更改", new ScreenRect(20, 100, 120, 22)), result.Blocks[2]);
    }

    [Fact]
    public async Task TranslateBlocksAsync_ResilientlyHandlesMutatedSpacingFullwidthOrStrippedMarkers()
    {
        var rawRegions = new[]
        {
            new OcrTextRegion("First Button", new ScreenRect(10, 10, 110, 20)),
            new OcrTextRegion("Second Button", new ScreenRect(10, 45, 115, 20)),
            new OcrTextRegion("Third Button", new ScreenRect(10, 80, 108, 20)),
        };

        // 1. MT alters marker spacing, drops '#', and converts brackets/digits to fullwidth CJK forms.
        var mutatedOrchestrator = new RecordingTranslationOrchestrator(_ =>
            "[ [ # 0 ] ] 第一个按钮\n\n[[1]] 第二个按钮\n\n【【＃２】】 第三个按钮");
        var mutatedService = new ScreenshotOverlayTranslationService(mutatedOrchestrator);
        var mutatedResult = await mutatedService.TranslateBlocksAsync(
            rawRegions,
            null,
            new ScreenRect(0, 0, 200, 120),
            LanguageCode.English,
            LanguageCode.ChineseSimplified);

        Assert.True(mutatedResult.IsSuccess);
        Assert.Equal(["第一个按钮", "第二个按钮", "第三个按钮"], mutatedResult.Blocks.Select(b => b.TranslatedText).ToArray());

        // 2. LLM strips the leading [[#0]] marker while keeping subsequent markers.
        var leadingStrippedOrchestrator = new RecordingTranslationOrchestrator(_ =>
            "第一个按钮\n\n[[#1]]\n第二个按钮\n\n[[#2]]\n第三个按钮");
        var leadingStrippedService = new ScreenshotOverlayTranslationService(leadingStrippedOrchestrator);
        var leadingStrippedResult = await leadingStrippedService.TranslateBlocksAsync(
            rawRegions,
            null,
            new ScreenRect(0, 0, 200, 120),
            LanguageCode.English,
            LanguageCode.ChineseSimplified);

        Assert.True(leadingStrippedResult.IsSuccess);
        Assert.Equal(["第一个按钮", "第二个按钮", "第三个按钮"], leadingStrippedResult.Blocks.Select(b => b.TranslatedText).ToArray());

        // 3. Provider strips all markers completely -> falls back cleanly to paragraph splitting.
        var paragraphFallbackOrchestrator = new RecordingTranslationOrchestrator(_ =>
            "第一个按钮\n\n第二个按钮\n\n第三个按钮");
        var paragraphFallbackService = new ScreenshotOverlayTranslationService(paragraphFallbackOrchestrator);
        var paragraphFallbackResult = await paragraphFallbackService.TranslateBlocksAsync(
            rawRegions,
            null,
            new ScreenRect(0, 0, 200, 120),
            LanguageCode.English,
            LanguageCode.ChineseSimplified);

        Assert.True(paragraphFallbackResult.IsSuccess);
        Assert.Equal(["第一个按钮", "第二个按钮", "第三个按钮"], paragraphFallbackResult.Blocks.Select(b => b.TranslatedText).ToArray());

        // 4. Provider strips markers and collapses double newlines to single newlines -> falls back cleanly to line splitting.
        var singleLineFallbackOrchestrator = new RecordingTranslationOrchestrator(_ =>
            "第一个按钮\n第二个按钮\n第三个按钮");
        var singleLineFallbackService = new ScreenshotOverlayTranslationService(singleLineFallbackOrchestrator);
        var singleLineFallbackResult = await singleLineFallbackService.TranslateBlocksAsync(
            rawRegions,
            null,
            new ScreenRect(0, 0, 200, 120),
            LanguageCode.English,
            LanguageCode.ChineseSimplified);

        Assert.True(singleLineFallbackResult.IsSuccess);
        Assert.Equal(["第一个按钮", "第二个按钮", "第三个按钮"], singleLineFallbackResult.Blocks.Select(b => b.TranslatedText).ToArray());
    }

    [Fact]
    public async Task TranslateBlocksAsync_WhenProviderFails_PropagatesFailureCleanly_AndResolvesFromDi()
    {
        var failingOrchestrator = new RecordingTranslationOrchestrator(
            _ => string.Empty,
            succeed: false,
            errorMessage: "Rate limit exceeded");
        var service = new ScreenshotOverlayTranslationService(failingOrchestrator);

        var failed = await service.TranslateBlocksAsync(
            [new OcrTextRegion("Hello", new ScreenRect(0, 0, 60, 20))],
            null,
            new ScreenRect(0, 0, 100, 40),
            LanguageCode.English,
            LanguageCode.ChineseSimplified);

        Assert.False(failed.IsSuccess);
        Assert.Empty(failed.Blocks);
        Assert.Equal("Rate limit exceeded", failed.ErrorMessage);

        var services = new ServiceCollection();
        services.AddPopTranslateCore();
        using var sp = services.BuildServiceProvider();
        Assert.IsType<ScreenshotOverlayTranslationService>(sp.GetRequiredService<IScreenshotOverlayTranslationService>());
    }

    [Fact]
    public async Task TranslateBlocksAsync_WithOpenAiProvider_SuppressesSingleWordDictionaryKeepsGlossaryAndInstructsMarkerPreservation()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"PopTranslate_OverlayPrompt_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var observedSystemPrompts = new List<string>();
            var handler = new PromptInspectingHttpHandler(async (req, ct) =>
            {
                var body = await req.Content!.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(body);
                var sysPrompt = doc.RootElement
                    .GetProperty("messages")[0]
                    .GetProperty("content")
                    .GetString() ?? string.Empty;
                lock (observedSystemPrompts)
                {
                    observedSystemPrompts.Add(sysPrompt);
                }

                var isBatch = body.Contains("[[#0]]", StringComparison.Ordinal);
                var reply = isBatch ? "[[#0]]\n常规设置\n[[#1]]\n保存更改" : "偏好设置";
                var sse = $"data: {JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content = reply } } } })}\n\ndata: [DONE]\n\n";
                var resp = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(sse, Encoding.UTF8),
                };
                resp.Content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
                return resp;
            });

            var services = new ServiceCollection();
            services.AddPopTranslateCore();
            services.Replace(ServiceDescriptor.Singleton<ISettingsStore>(sp =>
                new JsonSettingsStore(sp.GetRequiredService<ISecretProtector>(), Path.Combine(tempDir, "settings.json"))));
            services.Replace(ServiceDescriptor.Singleton<IProxyHttpClientFactory>(new StubHttpClientFactory(handler)));

            using var sp = services.BuildServiceProvider();
            var store = sp.GetRequiredService<ISettingsStore>();
            var protector = sp.GetRequiredService<ISecretProtector>();
            var settings = AppSettings.CreateDefault();
            settings.EnableSingleWordDictionary = true;
            settings.Glossary = [new GlossaryEntry { SourceTerm = "Settings", TargetTerm = "偏好设置" }];
            settings.Providers =
            [
                new ProviderInstanceConfig
                {
                    Id = "openai-overlay",
                    DisplayName = "OpenAI Overlay",
                    Kind = ProviderKind.OpenAiCompatible,
                    Role = ProviderRole.Translate,
                    Enabled = true,
                    SortOrder = 0,
                    BaseUrl = "https://mock-openai.local/v1",
                    Model = "gpt-4o-mini",
                    EncryptedApiKey = protector.Protect("sk-overlay"),
                },
            ];
            await store.SaveAsync(settings);

            var overlayService = sp.GetRequiredService<IScreenshotOverlayTranslationService>();

            // 1. Single-word UI button ("Settings") on overlay MUST NOT trigger dictionary phonetics/examples prompt,
            //    while STILL applying user terminology glossary!
            var singleResult = await overlayService.TranslateBlocksAsync(
                [new OcrTextRegion("Settings", new ScreenRect(10, 10, 80, 24))],
                fallbackFullText: null,
                imagePixelBounds: new ScreenRect(0, 0, 200, 60),
                sourceLanguage: LanguageCode.English,
                targetLanguage: LanguageCode.ChineseSimplified);

            Assert.True(singleResult.IsSuccess);
            Assert.Equal("偏好设置", singleResult.Blocks.Single().TranslatedText);
            var singlePrompt = Assert.Single(observedSystemPrompts);
            Assert.DoesNotContain("bilingual dictionary", singlePrompt, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("IPA", singlePrompt, StringComparison.Ordinal);
            Assert.Contains("Settings => 偏好设置", singlePrompt, StringComparison.Ordinal);
            Assert.DoesNotContain("[[#0]]", singlePrompt, StringComparison.Ordinal);

            observedSystemPrompts.Clear();

            // 2. Multi-block [[#0]] request MUST instruct the LLM to preserve [[#N]] markers verbatim!
            var multiResult = await overlayService.TranslateBlocksAsync(
                [
                    new OcrTextRegion("General Settings", new ScreenRect(10, 10, 120, 24)),
                    new OcrTextRegion("Save Changes", new ScreenRect(10, 50, 110, 24)),
                ],
                fallbackFullText: null,
                imagePixelBounds: new ScreenRect(0, 0, 200, 90),
                sourceLanguage: LanguageCode.English,
                targetLanguage: LanguageCode.ChineseSimplified);

            Assert.True(multiResult.IsSuccess);
            var multiPrompt = Assert.Single(observedSystemPrompts);
            Assert.Contains("[[#0]]", multiPrompt, StringComparison.Ordinal);
            Assert.Contains("[[#N]]", multiPrompt, StringComparison.Ordinal);
            Assert.Contains("Settings => 偏好设置", multiPrompt, StringComparison.Ordinal);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private sealed class PromptInspectingHttpHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            responder(request, cancellationToken);
    }

    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IProxyHttpClientFactory
    {
        public HttpClient CreateClient(ProxyConfig? proxyOverride = null, TimeSpan? timeout = null) =>
            new(handler, disposeHandler: false) { Timeout = timeout ?? TimeSpan.FromSeconds(30) };

        public HttpMessageHandler CreateHandler(ProxyConfig proxyConfig) => handler;

        public void InvalidateProxyCache() { }
    }

    private sealed class RecordingTranslationOrchestrator(
        Func<TranslationRequest, string> responder,
        bool succeed = true,
        string? errorMessage = null) : ITranslationOrchestrator
    {
        public List<TranslationRequest> Requests { get; } = [];

        public int CallCount => Requests.Count;

        public Task<TranslationResult> TranslateFirstAvailableAsync(
            TranslationRequest request,
            CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            var text = succeed ? responder(request) : string.Empty;
            return Task.FromResult(new TranslationResult(
                ProviderInstanceId: "mock-1",
                ProviderDisplayName: "Mock Translator",
                ProviderKind: ProviderKind.OpenAiCompatible,
                TranslatedText: text,
                DetectedSourceLanguage: LanguageCode.English,
                TargetLanguage: request.TargetLanguage,
                IsSuccess: succeed,
                ErrorMessage: errorMessage,
                Elapsed: TimeSpan.FromMilliseconds(10)));
        }

        public IAsyncEnumerable<ProviderStreamUpdate> TranslateParallelAsync(
            TranslationRequest request,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<TranslationBatchResult> TranslateAllAsync(
            TranslationRequest request,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<ProviderHealthCheckResult> TestProviderAsync(
            ProviderInstanceConfig config,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
