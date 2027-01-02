namespace EnviousWispr.Presentation.TranscribeFile;

/// <summary>
/// Which step the Transcribe a File page is on and what may happen next. Every move goes through here, so no step
/// can disagree with another. Ref: #924.
/// </summary>
public sealed class TranscribeFilePageState
{
    public TranscribeFileStep Step { get; private set; } = TranscribeFileStep.ChooseFile;

    public TranscribeFileSubPage SubPage { get; private set; }

    public bool HasFile { get; private set; }

    /// <summary>There are words to read.</summary>
    public bool HasDocument { get; private set; }

    public bool IsRunning { get; private set; }

    /// <summary>The Done step is titled "Stopped".</summary>
    public bool IsStopped { get; private set; }

    public bool CanGoBack => Step == TranscribeFileStep.SetUp && CanGo(BackTarget);

    private TranscribeFileStep BackTarget => HasDocument ? TranscribeFileStep.Done : TranscribeFileStep.ChooseFile;

    /// <summary>Whether a person may move to a step by click. Working is never one: only a run shows it.</summary>
    public bool CanGo(TranscribeFileStep target)
    {
        if (IsRunning || target == Step)
        {
            return false;
        }

        return target switch
        {
            TranscribeFileStep.ChooseFile => !HasDocument,
            // Forward without words is what Continue is for.
            TranscribeFileStep.SetUp => HasFile && (HasDocument || target < Step),
            TranscribeFileStep.Done => HasDocument,
            TranscribeFileStep.Working => false,
            _ => false,
        };
    }

    public bool Go(TranscribeFileStep target)
    {
        if (!CanGo(target))
        {
            return false;
        }

        MoveTo(target);
        return true;
    }

    public bool Back() => CanGoBack && Go(BackTarget);

    /// <summary>From the first step, with a file already in hand, on to Set up.</summary>
    public bool Continue()
    {
        if (IsRunning || !HasFile || Step != TranscribeFileStep.ChooseFile)
        {
            return false;
        }

        MoveTo(TranscribeFileStep.SetUp);
        return true;
    }

    /// <summary>A file was picked, dropped or handed in. The caller has already asked about unsaved words.</summary>
    public bool ChooseFile()
    {
        if (IsRunning)
        {
            return false;
        }

        HasFile = true;
        HasDocument = false;
        IsStopped = false;
        MoveTo(TranscribeFileStep.SetUp);
        return true;
    }

    /// <summary>New transcription, or the file removed.</summary>
    public bool Clear()
    {
        if (IsRunning)
        {
            return false;
        }

        HasFile = false;
        HasDocument = false;
        IsStopped = false;
        MoveTo(TranscribeFileStep.ChooseFile);
        return true;
    }

    /// <summary>Start, Try again or Clean it again, all from Set up.</summary>
    public bool StartRun()
    {
        if (IsRunning || !HasFile || Step != TranscribeFileStep.SetUp)
        {
            return false;
        }

        IsRunning = true;
        IsStopped = false;
        MoveTo(TranscribeFileStep.Working);
        return true;
    }

    /// <param name="hasWords">The run left words to read. Words from before a clean-again are never lost.</param>
    public bool EndRun(bool hasWords, bool stopped)
    {
        if (!IsRunning)
        {
            return false;
        }

        IsRunning = false;
        HasDocument |= hasWords;
        IsStopped = stopped && HasDocument;
        MoveTo(HasDocument ? TranscribeFileStep.Done : TranscribeFileStep.SetUp);
        return true;
    }

    /// <summary>Opens a choice on Set up. Once there are words the speech step is not repeated.</summary>
    public bool OpenSubPage(TranscribeFileSubPage page)
    {
        var speech = page is TranscribeFileSubPage.SpeechModel or TranscribeFileSubPage.Language;
        if (IsRunning || Step != TranscribeFileStep.SetUp || (speech && HasDocument))
        {
            return false;
        }

        SubPage = page;
        return true;
    }

    public void CloseSubPage() => SubPage = TranscribeFileSubPage.None;

    /// <summary>"Change the polish" on Done: Set up with the AI polish choice open.</summary>
    public bool ChangePolish() =>
        HasDocument && Go(TranscribeFileStep.SetUp) && OpenSubPage(TranscribeFileSubPage.AiPolish);

    private void MoveTo(TranscribeFileStep step)
    {
        Step = step;
        SubPage = TranscribeFileSubPage.None;
    }
}
