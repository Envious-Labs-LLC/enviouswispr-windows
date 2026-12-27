using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Sessions;

namespace EnviousWispr.Core.Diagnostics;

public sealed record AppLogEntry(
    DateTimeOffset Timestamp,
    AppEventCode Event,
    AppFailureCategory Failure = AppFailureCategory.None,
    long? ElapsedMilliseconds = null,
    DiagnosticProvider? Provider = null,
    AppErrorCode? ErrorCode = null,
    DiagnosticEngineChoice? Engine = null,
    DiagnosticHardwareClass? HardwareClass = null,
    DeterministicTextStage? Stage = null,
    DeterministicStageStatus? StageStatus = null,
    bool? Changed = null,
    DiagnosticRuntimeSelectionReason? RuntimeSelection = null,
    DeliveryStage? DeliveryStage = null,
    DeliveryFaultKind? Fault = null,
    DiagnosticRecognitionLanguage? RecognitionLanguage = null,
    DiagnosticSnippetImport? SnippetImport = null,
    DiagnosticWordImport? WordImport = null,
    CaseRepairDecision? CaseRepairDecision = null,
    DictationTakeOutcome? TakeOutcome = null,
    PasteKeyDiagnostic? PasteKeys = null,
    SpeechCheckDiagnostic? SpeechCheck = null,
    int? SystemError = null);
