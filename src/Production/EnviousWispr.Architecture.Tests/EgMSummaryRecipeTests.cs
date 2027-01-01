using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Meetings;
using EnviousWispr.Core.Settings;
using EnviousWispr.Core.Speakers;
using EnviousWispr.LLM.EgM;
using Xunit;

namespace EnviousWispr.Architecture.Tests;

public sealed class EgMSummaryRecipeTests
{
    private static readonly EgMSummaryTemplateSpec BusinessTemplate = new(
        Key: "decision-log",
        Name: "Decision Log",
        Sections: ["Overview", "Decisions", "Action items"],
        ActionSectionTitle: "Action items",
        Guidance: "Focus on agreed owners and dates.");

    [Fact]
    public void HighlightsSelectDropsEmptyLinesGapMarkersAndOrphanedSpeakerLabels()
    {
        var transcript = string.Join(
            '\n',
            [
                "[00:00] Speaker 1: [0:32]",
                "[00:05] Alice: Finalize the Q3 infrastructure budget of 450000 dollars by Friday afternoon.",
                "[00:10] [01:22]",
                "[00:14] Call: [0:05]",
                "Topic to cover before release:",
                "[00:25] Bob: Confirm blue green database cutover checklist across all three staging clusters.",
            ]);

        var highlights = MeetingSummaryHighlights.Select(transcript);

        Assert.Equal(3, highlights.Count);
        Assert.Contains(highlights, line => line.Contains("Alice: Finalize the Q3 infrastructure budget", StringComparison.Ordinal));
        Assert.Contains(highlights, line => line.Contains("Topic to cover before release:", StringComparison.Ordinal));
        Assert.Contains(highlights, line => line.Contains("Bob: Confirm blue green database cutover checklist", StringComparison.Ordinal));
        Assert.DoesNotContain(highlights, line => line.Contains("Speaker 1:", StringComparison.Ordinal));
        Assert.DoesNotContain(highlights, line => line.Contains("Call:", StringComparison.Ordinal));
    }

    [Fact]
    public void HighlightsSelectSpansAndCapsAtEightLinesWithin240Utf8Bytes()
    {
        var longDetails = new string('x', 320);
        var lines = Enumerable.Range(1, 20)
            .Select(i => $"[00:{i:00}] Speaker {i % 3 + 1}: Decision item number {i} confirms release gate checks {(i == 10 ? longDetails : "completed")}.")
            .ToArray();

        var highlights = MeetingSummaryHighlights.Select(string.Join('\n', lines));

        Assert.Equal(MeetingSummaryHighlights.MaxLines, highlights.Count);
        foreach (var line in highlights)
        {
            Assert.True(Encoding.UTF8.GetByteCount(line) <= MeetingSummaryHighlights.MaxLineBytes);
        }

        // Verify at least one multi-byte ellipsis truncation occurred on the oversized line.
        var multiByteInput = "[00:01] Alice: " + string.Concat(Enumerable.Repeat("\u6F22", 90));
        var multiByteHighlights = MeetingSummaryHighlights.Select(multiByteInput);
        var single = Assert.Single(multiByteHighlights);
        Assert.EndsWith("\u2026", single, StringComparison.Ordinal);
        Assert.True(Encoding.UTF8.GetByteCount(single) <= MeetingSummaryHighlights.MaxLineBytes);
    }

    [Fact]
    public void HighlightsSelectHandlesUnsegmentedJapaneseWithoutSpaces()
    {
        var transcript = string.Join(
            '\n',
            [
                "[00:00] Tanaka: 来週の金曜日までに新しい認証サーバーの本番移行テストを完了させます。",
                "[00:12] Sato: はい",
                "[00:18] Suzuki: バックアップ手順とロールバック条件を設計書に追記しました。",
            ]);

        var highlights = MeetingSummaryHighlights.Select(transcript);

        Assert.Equal(2, highlights.Count);
        Assert.All(highlights, line => Assert.DoesNotContain("はい", line, StringComparison.Ordinal));
    }

    [Fact]
    public void HighlightsFormatMarkdownEscapesMarkdownSyntaxAndContainsNoDashes()
    {
        var markdown = MeetingSummaryHighlights.FormatMarkdown(
            ["Use *strict* checks in [prod] & verify `config_v2` > 0 | retry ~2x."]);

        Assert.StartsWith("## Highlights\n\n", markdown, StringComparison.Ordinal);
        Assert.Contains(@"\*strict\*", markdown, StringComparison.Ordinal);
        Assert.Contains(@"\[prod\]", markdown, StringComparison.Ordinal);
        Assert.Contains(@"\&", markdown, StringComparison.Ordinal);
        Assert.Contains(@"\`config\_v2\`", markdown, StringComparison.Ordinal);
        Assert.DoesNotContain("\u2013", markdown, StringComparison.Ordinal);
        Assert.DoesNotContain("\u2014", markdown, StringComparison.Ordinal);
    }

    [Fact]
    public void EnsureTaggedTurnsNormalizesWindowsClockPrefixesMapsSelfIdentityAndMergesConsecutiveTurns()
    {
        var raw = string.Join(
            '\n',
            [
                "[00:00] Alex Morgan: Welcome everyone to the kickoff.",
                "[00:03] Alex Morgan: Let us review the launch schedule first.",
                "[00:08] Speaker 2: uh-huh",
                "[00:12] Speaker 2: We finalized the vendor contract on Thursday morning.",
            ]);
        var speakers = new Dictionary<int, string>
        {
            [-1] = "Alex Morgan",
            [2] = "Priya Shah",
        };

        var tagged = EgMSummaryRecipe.EnsureTaggedTurns(raw, speakers);
        var clean = EgMSummaryRecipe.StripTurnPrefixes(tagged);

        Assert.Contains("[T1] You: Welcome everyone to the kickoff. Let us review the launch schedule first.", tagged, StringComparison.Ordinal);
        Assert.Contains("[T4] Priya Shah: We finalized the vendor contract on Thursday morning.", tagged, StringComparison.Ordinal);
        Assert.DoesNotContain("uh-huh", tagged, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("[T1]", clean, StringComparison.Ordinal);
        Assert.Contains("You: Welcome everyone", clean, StringComparison.Ordinal);

        // Collision guard: if another speaker has the exact same name as You (-1), do not collapse them to You.
        var sharedNameTagged = EgMSummaryRecipe.EnsureTaggedTurns(
            "[00:00] Speaker 1: Sharing the same first name.",
            new Dictionary<int, string> { [-1] = "Alex", [1] = "Alex" });
        Assert.Contains("[T1] Alex: Sharing the same first name.", sharedNameTagged, StringComparison.Ordinal);
    }

    [Fact]
    public void DetectLanguageCodePrefersCallerHintAndDetectsScriptsAndStopwords()
    {
        Assert.Equal("es", EgMSummaryRecipe.DetectLanguageCode("Hello world", "es-ES"));
        Assert.Equal("ja", EgMSummaryRecipe.DetectLanguageCode("明日の会議で新しい機能について話し合います。"));
        Assert.Equal("zh", EgMSummaryRecipe.DetectLanguageCode("我们今天下午讨论下个季度的研发预算和交付时间表。"));
        Assert.Equal("ko", EgMSummaryRecipe.DetectLanguageCode("다음 주 금요일까지 새로운 API 통합 테스트를 완료해야 합니다."));
        Assert.Equal("ru", EgMSummaryRecipe.DetectLanguageCode("Мы обсудили план запуска продукта на следующей неделе."));
        Assert.Equal("fr", EgMSummaryRecipe.DetectLanguageCode("Bonjour, nous avons validé le budget pour le projet dans cette réunion avec les équipes."));
        Assert.Equal("de", EgMSummaryRecipe.DetectLanguageCode("Wir haben heute mit dem Team den Zeitplan für die Auslieferung nicht geändert und das ist fertig."));
        Assert.Equal("en", EgMSummaryRecipe.DetectLanguageCode("We agreed on the deployment window for next Tuesday."));
    }

    [Fact]
    public void BuildFactsBlockAndRenderGroundedFactsBlockAnchorMetadataAndCustomVocabulary()
    {
        var facts = new EgMSummaryPromptFacts(
            StartedAt: new DateTimeOffset(2027, 3, 18, 14, 0, 0, TimeSpan.FromHours(-5)),
            RecordedDurationMs: 1_800_000,
            CallAppName: "Zoom",
            CalendarTitle: "Q2 Platform Reliability Sync",
            Participants:
            [
                new EgMSummaryParticipant("Jordan Lee", "jordan@acme.example", "acme.example", IsSelf: true, IsOrganizer: true),
                new EgMSummaryParticipant("Priya Nair", "priya@acme.example", "acme.example"),
            ],
            ScheduledDurationMinutes: 30,
            UserName: "Jordan Lee",
            UserContext: "Staff Reliability Engineer",
            SelfEmailDomain: "acme.example",
            SelfIsOrganizer: true);

        var rawFacts = EgMSummaryRecipe.BuildFactsBlock(
            facts,
            callWithLine: "Priya Nair",
            callParties: null,
            userName: null,
            userContext: null,
            speakerNames: new Dictionary<int, string> { [-1] = "Jordan Lee", [2] = "Priya Nair" });

        var rendered = EgMSummaryRecipe.RenderGroundedFactsBlock(
            rawFacts,
            "Priya Nair: Let us verify EnvoyGateway latency.",
            EgMSummaryRecipe.FormatVocabularyHint(
                [
                    new CustomWordEntry(["envoy gateway"], "EnvoyGateway", category: WordCategory.Brand),
                    new CustomWordEntry(["ignored"], "ignored", category: WordCategory.General, origin: CustomWordOrigin.Builtin),
                ]));

        Assert.Contains("Q2 Platform Reliability Sync", rawFacts, StringComparison.Ordinal);
        Assert.Contains("Call with (the other party on this phone call): Priya Nair", rendered, StringComparison.Ordinal);
        Assert.Contains("Preferred spellings from user's dictionary (apply ONLY if those terms were spoken in the call): EnvoyGateway", rendered, StringComparison.Ordinal);
        Assert.True(rendered.Length <= EgMSummaryRecipe.RenderedFactsMaxCharacters);
    }

    [Fact]
    public void PromptsIncludeExpectedLanguageNotesAndNoEmOrEnDashes()
    {
        var system = EgMSummaryRecipe.BuildV52mSystemPrompt("fr", hasNotes: true, template: BusinessTemplate);
        var shortAutoOnePass = EgMSummaryRecipe.BuildV51OnePassPrompt(
            "You: Let us cut over at 10 AM.",
            "Call context:\nCall with: Alice",
            "[N1] Check firewall rule",
            "fr",
            txToks: 120,
            template: null);
        var templatedOnePass = EgMSummaryRecipe.BuildV51OnePassPrompt(
            "You: Let us cut over at 10 AM.",
            "Call context:\nCall with: Alice",
            "[N1] Check firewall rule",
            "fr",
            txToks: 120,
            template: BusinessTemplate);
        var reduce = EgMSummaryRecipe.BuildV51ReducePrompt(
            "Part 1 Evidence:\nKey decision made.",
            factsBlock: string.Empty,
            taggedNotes: "[N1] Check firewall rule",
            langCode: "fr",
            template: BusinessTemplate);

        Assert.Contains("French", system, StringComparison.Ordinal);
        Assert.Contains("[N#]", system, StringComparison.Ordinal);
        Assert.Contains("## Decisions", system, StringComparison.Ordinal);
        Assert.Contains("~30-90 words", shortAutoOnePass, StringComparison.Ordinal);
        Assert.Contains("## Decisions", templatedOnePass, StringComparison.Ordinal);
        Assert.Contains("[N1] Check firewall rule", reduce, StringComparison.Ordinal);
        Assert.Contains("Action items", reduce, StringComparison.Ordinal);

        var combined = system + shortAutoOnePass + templatedOnePass + reduce;
        Assert.DoesNotContain("\u2013", combined, StringComparison.Ordinal);
        Assert.DoesNotContain("\u2014", combined, StringComparison.Ordinal);
    }

    [Fact]
    public void SplitHeaderParsesWrappedHeadersAndSuppressesSyntheticCallAudioTitle()
    {
        var normal = EgMSummaryRecipe.SplitHeader(
            "**Title: Platform Migration Kickoff.**\n__Subtitle: Finalized Q2 deployment milestones.__\n\n## Overview\nTeam aligned on rollout.");

        Assert.Equal("Platform Migration Kickoff", normal.Title);
        Assert.Equal("Finalized Q2 deployment milestones.", normal.Subtitle);
        Assert.Equal("## Overview\nTeam aligned on rollout.", normal.Summary);

        var synthetic = EgMSummaryRecipe.SplitHeader(
            "Title: Call with Call audio\nSubtitle: Quick catchup\n\n## Overview\nDiscussed milestones.");

        Assert.Null(synthetic.Title);
        Assert.Equal("Quick catchup", synthetic.Subtitle);
        Assert.Equal("## Overview\nDiscussed milestones.", synthetic.Summary);
    }

    [Fact]
    public void VerificationHelpersDetectUngroundedNumbersAndMissingNotesAcrossWordForms()
    {
        var cleanTx = "You: Our target budget is forty two million dollars with 20% headroom by 2027-04-15.";
        var notes = "[N1] Reserve $50,000 for failover testing and do not deploy before May 12.";

        var ungrounded = EgMSummaryRecipe.FindUngroundedNumbers(
            "Budget is $42M with 20% headroom, plus an extra 999 seats and 73.5% discount.",
            cleanTx,
            notes);

        Assert.DoesNotContain("$42M", ungrounded);
        Assert.DoesNotContain("20%", ungrounded);
        Assert.Contains("999", ungrounded);
        Assert.Contains("73.5", ungrounded);

        var missingFromBadDraft = EgMSummaryRecipe.FindMissingNotes(
            "The team discussed failover testing and scheduled the release.",
            notes);
        Assert.Contains(missingFromBadDraft, note => note.StartsWith("[N1]", StringComparison.Ordinal));

        var missingFromGoodDraft = EgMSummaryRecipe.FindMissingNotes(
            "We reserved $50,000 for failover testing and agreed not to deploy before May 12.",
            notes);
        Assert.Empty(missingFromGoodDraft);
    }

    [Fact]
    public void CleanupHelpersStripThinkBlocksCheckboxesAndEmptySections()
    {
        var withThink = "<|thought|>\ninternal plan<channel|>Title: Sync\nSubtitle: Quick sync\n<think>scratchpad</think>\n\n## Overview\nAligned.";
        var stripped = EgMSummaryRecipe.StripInlineThink(withThink);
        Assert.Equal("Title: Sync\nSubtitle: Quick sync\n## Overview\nAligned.", stripped);

        var drafted = "## Overview\n- [x] Done remark\nAligned.\n\n## Decisions\nNone.\n\n## Action items\n- [x] Hallucinated done\n- [ ] File ticket\n- [ ]  \n- Review metrics";
        var sanitized = EgMSummaryRecipe.SanitizeCheckboxes(drafted, taggedNotes: string.Empty);
        var noEmptyBoxes = EgMSummaryRecipe.ScrubEmptyCheckboxes(sanitized);
        var cleaned = EgMSummaryRecipe.ScrubEmptyPlaceholderSections(noEmptyBoxes, BusinessTemplate);

        Assert.Contains("## Overview\n- Done remark\nAligned.", cleaned, StringComparison.Ordinal);
        Assert.DoesNotContain("## Decisions", cleaned, StringComparison.Ordinal);
        Assert.DoesNotContain("[x]", cleaned, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("- [ ]  ", cleaned, StringComparison.Ordinal);
        Assert.Contains("- Hallucinated done", cleaned, StringComparison.Ordinal);
        Assert.Contains("- [ ] File ticket", cleaned, StringComparison.Ordinal);
        Assert.Contains("- Review metrics", cleaned, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsyncSinglePassCleanDraftSucceedsWithoutAudit()
    {
        var stages = new List<string>();
        var request = new EgMSummaryGenerationRequest(
            Transcript: "[00:00] Speaker 1: Let us target 250 active users this quarter.\n[00:08] Speaker 2: Agreed on the rollout.",
            SpeakerNames: new Dictionary<int, string> { [-1] = "Alex", [1] = "Alex", [2] = "Sam" });

        var result = await EgMSummaryRecipe.ExecuteAsync(
            request,
            (call, _) =>
            {
                stages.Add(call.Stage);
                return Task.FromResult(new PromptCompletionResult(
                    PromptCompletionStatus.Succeeded,
                    "Title: Q1 Launch Sync\nSubtitle: Targeted 250 active users.\n\n## Overview\nYou and Sam agreed to target 250 active users this quarter."));
            });

        Assert.True(result.Succeeded);
        Assert.False(result.InParts);
        Assert.False(result.UsedHighlightsFallback);
        Assert.False(result.AuditRan);
        Assert.Equal(1, result.ModelCallCount);
        Assert.Equal(["pass1"], stages);
        Assert.Equal("Q1 Launch Sync", result.SuggestedTitle);
        Assert.Equal("Targeted 250 active users.", result.Subtitle);
        Assert.StartsWith("## Overview", result.SummaryText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsyncHasUserTypedTitlePreservesLockWhileStrippingHeaderFromBody()
    {
        var request = new EgMSummaryGenerationRequest(
            Transcript: "[00:00] Alice: Ship telemetry patch on Thursday.",
            HasUserTypedTitle: true,
            ExistingTitle: "Founder Custom Title");

        var result = await EgMSummaryRecipe.ExecuteAsync(
            request,
            (_, _) => Task.FromResult(new PromptCompletionResult(
                PromptCompletionStatus.Succeeded,
                "Title: Model Proposed Title\nSubtitle: Telemetry patch Thursday.\n\n## Overview\nShip telemetry patch on Thursday.")));

        Assert.True(result.Succeeded);
        Assert.Null(result.SuggestedTitle);
        Assert.Equal("Telemetry patch Thursday.", result.Subtitle);
        Assert.Equal("## Overview\nShip telemetry patch on Thursday.", result.SummaryText);
    }

    [Fact]
    public async Task ExecuteAsyncUngroundedNumberTriggersIndependentAuditorPass()
    {
        var calls = new List<EgMSummaryRecipeStageCall>();
        var request = new EgMSummaryGenerationRequest(
            Transcript: "[00:00] Alice: Our staging pool needs 12 nodes before Friday.");

        var result = await EgMSummaryRecipe.ExecuteAsync(
            request,
            (call, _) =>
            {
                calls.Add(call);
                if (call.Stage == "pass1")
                {
                    return Task.FromResult(new PromptCompletionResult(
                        PromptCompletionStatus.Succeeded,
                        "Title: Staging Pool\nSubtitle: Cluster size planned.\n\n## Overview\nWe will allocate 999 nodes before Friday."));
                }

                Assert.Equal("pass2_audit", call.Stage);
                Assert.Contains("999", call.UserMessage, StringComparison.Ordinal);
                return Task.FromResult(new PromptCompletionResult(
                    PromptCompletionStatus.Succeeded,
                    "Title: Staging Pool\nSubtitle: Cluster size planned.\n\n## Overview\nWe will allocate 12 nodes before Friday."));
            });

        Assert.True(result.Succeeded);
        Assert.True(result.AuditRan);
        Assert.Equal(2, result.ModelCallCount);
        Assert.False(result.InParts);
        Assert.Contains("12 nodes", result.SummaryText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsyncLongTranscriptChunksMapAndReducesIntoMultiPartSummary()
    {
        var longTurns = Enumerable.Range(1, 320)
            .Select(i => $"[00:{i % 60:00}] Speaker {i % 2 + 1}: Discussion item {i} confirms architecture boundary checks and latency budget {10 + i % 5} milliseconds.")
            .ToArray();
        var request = new EgMSummaryGenerationRequest(
            Transcript: string.Join('\n', longTurns),
            ContextTokens: 12_000,
            OutputReserveTokens: 2_048);

        var stages = new List<string>();
        var result = await EgMSummaryRecipe.ExecuteAsync(
            request,
            (call, _) =>
            {
                stages.Add(call.Stage);
                if (call.Stage.StartsWith("map:", StringComparison.Ordinal))
                {
                    return Task.FromResult(new PromptCompletionResult(
                        PromptCompletionStatus.Succeeded,
                        "- Verified latency budget and architecture boundary checks."));
                }

                return Task.FromResult(new PromptCompletionResult(
                    PromptCompletionStatus.Succeeded,
                    "Title: Architecture Latency Review\nSubtitle: Confirmed boundary checks across modules.\n\n## Overview\nTeam verified latency budgets across all parts."));
            });

        Assert.True(result.Succeeded);
        Assert.True(result.InParts);
        Assert.True(stages.Count >= 3);
        Assert.Contains(stages, s => s.StartsWith("map:1/", StringComparison.Ordinal));
        Assert.Equal("pass1_reduce", stages[^1]);
    }

    [Fact]
    public async Task ExecuteAsyncInputTooLargeOnPass1FallsBackToChunkedMapReduceAndSplitsTruncatedChunk()
    {
        var longTurns = Enumerable.Range(1, 40)
            .Select(i => $"[00:{i:00}] Alice: Step {i} covers migration readiness and database verification.")
            .ToArray();
        var request = new EgMSummaryGenerationRequest(
            Transcript: string.Join('\n', longTurns),
            ContextTokens: 16_384);

        var stages = new List<string>();
        var failedMapOnce = false;
        var result = await EgMSummaryRecipe.ExecuteAsync(
            request,
            (call, _) =>
            {
                stages.Add(call.Stage);
                if (call.Stage == "pass1")
                {
                    return Task.FromResult(new PromptCompletionResult(
                        PromptCompletionStatus.InputTooLarge,
                        Error: new AppError(AppErrorCode.PolishInputTooLarge, AppErrorStage.MeetingSummary, CanRetry: false)));
                }

                if (call.Stage.StartsWith("map:", StringComparison.Ordinal) && !failedMapOnce)
                {
                    failedMapOnce = true;
                    return Task.FromResult(new PromptCompletionResult(
                        PromptCompletionStatus.OutputTruncated,
                        Error: new AppError(AppErrorCode.PolishOutputTruncated, AppErrorStage.MeetingSummary, CanRetry: true)));
                }

                if (call.Stage.StartsWith("map:", StringComparison.Ordinal))
                {
                    return Task.FromResult(new PromptCompletionResult(
                        PromptCompletionStatus.Succeeded,
                        "- Verified migration readiness."));
                }

                return Task.FromResult(new PromptCompletionResult(
                    PromptCompletionStatus.Succeeded,
                    "Title: Migration Readiness\nSubtitle: Database verification confirmed.\n\n## Overview\nAll migration steps verified."));
            });

        Assert.True(result.Succeeded);
        Assert.True(result.InParts);
        Assert.True(stages.Count(s => s.StartsWith("map:", StringComparison.Ordinal)) >= 2);
        Assert.Equal("pass1_reduce", stages[^1]);
    }

    [Fact]
    public async Task ExecuteAsyncModelFailureOrMalformedHeaderOnlyOutputFallsBackToHighlights()
    {
        var transcript = "[00:00] Alice: Agreed to ship the Windows EG-M runtime before Friday cutoff.\n[00:08] Bob: Confirmed zero em dashes in customer copy.";
        var failedResult = await EgMSummaryRecipe.ExecuteAsync(
            new EgMSummaryGenerationRequest(Transcript: transcript),
            (_, _) => Task.FromResult(new PromptCompletionResult(
                PromptCompletionStatus.Failed,
                Error: new AppError(AppErrorCode.PolishProviderServerError, AppErrorStage.MeetingSummary, CanRetry: true))));

        Assert.True(failedResult.Succeeded);
        Assert.True(failedResult.UsedHighlightsFallback);
        Assert.Equal(EgMSummaryFailureReason.Failed, failedResult.RecoverySourceFailure);
        Assert.Null(failedResult.SuggestedTitle);
        Assert.StartsWith("## Highlights\n\n", failedResult.SummaryText, StringComparison.Ordinal);

        var malformedResult = await EgMSummaryRecipe.ExecuteAsync(
            new EgMSummaryGenerationRequest(Transcript: transcript),
            (_, _) => Task.FromResult(new PromptCompletionResult(
                PromptCompletionStatus.Succeeded,
                "Title: Only Header\nSubtitle: Missing Body")));

        Assert.True(malformedResult.Succeeded);
        Assert.True(malformedResult.UsedHighlightsFallback);
        Assert.Equal(EgMSummaryFailureReason.Empty, malformedResult.RecoverySourceFailure);
    }

    [Theory]
    [InlineData(PromptCompletionStatus.Cancelled, EgMSummaryFailureReason.Cancelled)]
    [InlineData(PromptCompletionStatus.Rejected, EgMSummaryFailureReason.Rejected)]
    public async Task ExecuteAsyncCancelledOrRejectedDoesNotRecoverWithHighlights(
        PromptCompletionStatus status,
        EgMSummaryFailureReason expectedReason)
    {
        var result = await EgMSummaryRecipe.ExecuteAsync(
            new EgMSummaryGenerationRequest(Transcript: "[00:00] Alice: Ship milestone on Friday."),
            (_, _) => Task.FromResult(new PromptCompletionResult(
                status,
                Error: new AppError(
                    status == PromptCompletionStatus.Cancelled ? AppErrorCode.Cancelled : AppErrorCode.PolishBadRequest,
                    AppErrorStage.MeetingSummary,
                    CanRetry: false))));

        Assert.False(result.Succeeded);
        Assert.False(result.UsedHighlightsFallback);
        Assert.Equal(expectedReason, result.FailureReason);
        Assert.Null(result.SummaryText);
    }

    [Fact]
    public async Task ExecuteAsyncWindowTooSmallRespectsHighlightsAllowance()
    {
        var tiny = new EgMSummaryGenerationRequest(
            Transcript: "[00:00] Alice: Confirm the deployment window is set for Friday at 2 PM.",
            ContextTokens: 512,
            AllowHighlightsFallback: false);

        var strict = await EgMSummaryRecipe.ExecuteAsync(
            tiny,
            (_, _) => throw new InvalidOperationException("Model should not be invoked when window is too small."));

        Assert.False(strict.Succeeded);
        Assert.Equal(EgMSummaryFailureReason.WindowTooSmall, strict.FailureReason);

        var recovered = await EgMSummaryRecipe.ExecuteAsync(
            tiny with { AllowHighlightsFallback = true },
            (_, _) => throw new InvalidOperationException("Model should not be invoked when window is too small."));

        Assert.True(recovered.Succeeded);
        Assert.True(recovered.UsedHighlightsFallback);
        Assert.Equal(EgMSummaryFailureReason.WindowTooSmall, recovered.RecoverySourceFailure);
    }

    [Fact]
    public void EgMModuleHasZeroRegexOptionsCompiledAndZeroDashesInFallbackAndPrompts()
    {
        var egmTypes = typeof(EgMSummaryRecipe).Assembly
            .GetTypes()
            .Where(t => string.Equals(t.Namespace, typeof(EgMSummaryRecipe).Namespace, StringComparison.Ordinal))
            .ToArray();

        Assert.NotEmpty(egmTypes);
        const BindingFlags AnyStaticOrInstance =
            BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        foreach (var type in egmTypes)
        {
            foreach (var field in type.GetFields(AnyStaticOrInstance))
            {
                if (field.FieldType == typeof(Regex) && field.IsStatic)
                {
                    var regex = (Regex?)field.GetValue(null);
                    if (regex is not null)
                    {
                        Assert.False(regex.Options.HasFlag(RegexOptions.Compiled), $"{type.Name}.{field.Name} must not use RegexOptions.Compiled.");
                    }
                }
            }

            foreach (var method in type.GetMethods(AnyStaticOrInstance))
            {
                var genAttr = method.GetCustomAttribute<GeneratedRegexAttribute>();
                if (genAttr is not null)
                {
                    Assert.False(genAttr.Options.HasFlag(RegexOptions.Compiled), $"{type.Name}.{method.Name} must not use RegexOptions.Compiled.");
                    Assert.True(genAttr.MatchTimeoutMilliseconds > 0, $"{type.Name}.{method.Name} must specify a regex timeout.");
                }
            }
        }

        Assert.DoesNotContain("\u2013", MeetingSummaryHighlights.DefaultHeading + MeetingSummaryHighlights.DefaultExplanation, StringComparison.Ordinal);
        Assert.DoesNotContain("\u2014", MeetingSummaryHighlights.DefaultHeading + MeetingSummaryHighlights.DefaultExplanation, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CallTimeoutExpiryMapsToTimedOutEvenWhenTransportReturnsCancelled()
    {
        var req = new EgMSummaryGenerationRequest(
            Transcript: "[00:00] Alice: Ship the Windows EG-M toggle with 16 GB minimum memory check.",
            CallTimeout: TimeSpan.FromMilliseconds(25),
            AllowHighlightsFallback: false);

        var result = await EgMSummaryRecipe.ExecuteAsync(
            req,
            async (_, ct) =>
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return new PromptCompletionResult(
                        PromptCompletionStatus.Cancelled,
                        Error: new AppError(AppErrorCode.Cancelled, AppErrorStage.MeetingSummary, CanRetry: false));
                }

                return new PromptCompletionResult(PromptCompletionStatus.Succeeded, Content: "unexpected");
            });

        Assert.False(result.Succeeded);
        Assert.Equal(EgMSummaryFailureReason.TimedOut, result.FailureReason);
    }

    [Fact]
    public async Task ChunkedReductionCompressesOversizedExtractsHierarchicallyToFitModelContext()
    {
        var turns = Enumerable.Range(1, 750)
            .Select(i => $"[00:{i % 60:D2}] Alice: Topic batch {i} reviewed revenue metric {100 + i} dollars with engineering and finance signoff scheduled for quarter {((i - 1) % 4) + 1} with extended discussion details around rollout dependencies, compliance milestones, regional launch budgets, and live verification checks across multiple product teams.")
            .ToArray();
        var longTranscript = string.Join('\n', turns);
        var seenStages = new List<string>();
        var oversizedEvidenceSentence = string.Join(' ', Enumerable.Repeat("Verified metric milestone detail preserved with exact quarterly qualifier and regional owner attribution.", 70));

        var req = new EgMSummaryGenerationRequest(
            Transcript: longTranscript,
            ContextTokens: 11_000,
            OutputReserveTokens: 2_304,
            AllowHighlightsFallback: false);

        var result = await EgMSummaryRecipe.ExecuteAsync(
            req,
            (call, _) =>
            {
                seenStages.Add(call.Stage);
                if (call.Stage.StartsWith("map:", StringComparison.Ordinal))
                {
                    return Task.FromResult(new PromptCompletionResult(
                        PromptCompletionStatus.Succeeded,
                        Content: $"### Verified Facts & Exact Qualifiers\n- {oversizedEvidenceSentence}"));
                }

                if (call.Stage.StartsWith("reduce_merge:", StringComparison.Ordinal))
                {
                    return Task.FromResult(new PromptCompletionResult(
                        PromptCompletionStatus.Succeeded,
                        Content: "### Verified Facts & Exact Qualifiers\n- Consolidated revenue metric 101 dollars approved across quarters 1 to 4."));
                }

                if (call.Stage == "pass1_reduce")
                {
                    Assert.True(
                        call.UserMessage.Length < 12_000,
                        $"Expected hierarchical reduce prompt to stay compact, got length {call.UserMessage.Length}.");
                    return Task.FromResult(new PromptCompletionResult(
                        PromptCompletionStatus.Succeeded,
                        Content: "Title: Quarterly Finance Sync\nSubtitle: Team consolidated revenue targets and rollout dependencies.\n\n## Overview\n- Consolidated quarterly metrics with finance signoff."));
                }

                return Task.FromResult(new PromptCompletionResult(
                    PromptCompletionStatus.Succeeded,
                    Content: "Title: Quarterly Finance Sync\nSubtitle: Team consolidated revenue targets and rollout dependencies.\n\n## Overview\n- Consolidated quarterly metrics with finance signoff."));
            });

        Assert.True(result.Succeeded, result.FailureReason.ToString());
        Assert.Contains(seenStages, s => s.StartsWith("reduce_merge:", StringComparison.Ordinal));
        Assert.Contains("pass1_reduce", seenStages);
    }
}
