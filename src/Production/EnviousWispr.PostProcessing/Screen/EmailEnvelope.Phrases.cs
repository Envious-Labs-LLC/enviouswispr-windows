using System.Collections.Frozen;

namespace EnviousWispr.PostProcessing.Screen;

public static partial class EmailEnvelope
{
    /// <param name="Text">Lowercase, as it is matched.</param>
    /// <param name="NeedsName">"Dear" is not a greeting alone.</param>
    /// <param name="NeedsMark">"Lieber Kaffee als Tee": an ordinary word too, so a pause must follow the name.</param>
    /// <param name="AnyAddressee">"Dear hiring manager,": any few words up to the comma are the person.</param>
    private sealed record GreetingPhrase(string Text, bool NeedsName = false, bool NeedsMark = false, bool AnyAddressee = false);

    private enum SignOffKind
    {
        /// <summary>"Thanks", "cheers": can also be said to the person who is named after it.</summary>
        Thanks,

        /// <summary>"Kind regards": only the writer's name can follow.</summary>
        Regards,

        /// <summary>"Sincerely", "much appreciated": also ends an ordinary sentence, so a pause is needed.</summary>
        Formal,

        /// <summary>"Best", "love": a pause and a name are needed.</summary>
        OrdinaryWord,

        /// <summary>"See you tomorrow, Maria" can be said to Maria.</summary>
        Goodbye,
    }

    private sealed record SignOffPhrase(string Text, SignOffKind Kind);

    /// <summary>One language's words, the same lists as the macOS rules.</summary>
    private sealed class Phrases
    {
        public required GreetingPhrase[] Greetings { get; init; }

        /// <summary>Lowercase ways to address several people.</summary>
        public required string[] Groups { get; init; }

        public required string[] Titles { get; init; }

        public required SignOffPhrase[] SignOffs { get; init; }

        /// <summary>Capitalised words that are never a name here.</summary>
        public required FrozenSet<string> NotNames { get; init; }

        public required string And { get; init; }

        /// <summary>"It is late, so could you send it".</summary>
        public required string[] Joins { get; init; }

        /// <summary>"No, thanks" is an answer, "regards, and best regards" is a list.</summary>
        public required FrozenSet<string> Refusals { get; init; }

        /// <summary>A few words before "thanks" these make it a part of the sentence: "tell the team thanks".</summary>
        public FrozenSet<string> Quotes { get; init; } = FrozenSet<string>.Empty;

        /// <summary>The same right before it: "a big thank you", "the note reads thanks".</summary>
        public FrozenSet<string> OwnsClosing { get; init; } = FrozenSet<string>.Empty;

        /// <summary>Goodbyes that also mean "until then".</summary>
        public FrozenSet<string> Deadlines { get; init; } = FrozenSet<string>.Empty;

        /// <summary>"She signed the letter kind regards Omar".</summary>
        public FrozenSet<string> Signs { get; init; } = FrozenSet<string>.Empty;

        /// <summary>"What suits the team best".</summary>
        public FrozenSet<string> TakesBest { get; init; } = FrozenSet<string>.Empty;

        /// <summary>"Send her kind regards".</summary>
        public FrozenSet<string> Sends { get; init; } = FrozenSet<string>.Empty;

        /// <summary>"Best Buy", "Love Actually".</summary>
        public FrozenSet<string> Brands { get; init; } = FrozenSet<string>.Empty;

        /// <summary>
        /// After a name with no pause, these start the message. "Will" and "is" are missing on purpose:
        /// "Hi Tom will join us" is news about Tom.
        /// </summary>
        public IEnumerable<string> Openings => Questions.Concat(Statements);

        public required string[] Questions { get; init; }

        public required string[] Statements { get; init; }

        /// <summary>More ways to start a question. After "Hi Tom" these can also be news about Tom.</summary>
        public string[] OtherQuestions { get; init; } = [];

        /// <summary>"Hi team please join": groups that need no pause before the message.</summary>
        public FrozenSet<string> OpenGroups { get; init; } = FrozenSet<string>.Empty;

        /// <summary>Only English has the words to tell "before Friday thanks" from "she said thanks".</summary>
        public bool SplitsWithoutPause => Quotes.Count > 0;

        /// <summary>German writes the body after "Hallo Maria," in lower case, and no comma after "Viele Grüße".</summary>
        public bool LowercasesAfterGreeting { get; init; }

        public bool NoCommaAfterSignOff { get; init; }

        public static Phrases Of(EmailLanguage language) => language switch
        {
            EmailLanguage.English => English,
            EmailLanguage.German => German,
            EmailLanguage.French => French,
            EmailLanguage.Spanish => Spanish,
        };

        public bool OpensMessage(string text)
        {
            var rest = DropInline(text);
            return rest.StartsWith('¿') || Openings.Any(opening => Matching(opening, rest) is not null);
        }

        /// <summary>"Can you send it", "it is late, so could you send it".</summary>
        public bool Asks(string sentence) =>
            sentence.Split(',', StringSplitOptions.RemoveEmptyEntries).Any(part =>
            {
                var text = DropInline(part);
                var joined = Joins.Select(join => Matching(join, text)).FirstOrDefault(found => found is not null);
                var start = joined is null ? text : DropInline(joined);
                return Questions.Concat(OtherQuestions).Any(question => Matching(question, start) is not null);
            });

        /// <summary>"Tell the rest of the crew" makes "thanks" a part of the sentence. "Give me a call" does not.</summary>
        public bool QuotesClosing(string[] spoken, int reach)
        {
            for (var index = Math.Max(0, spoken.Length - reach); index < spoken.Length; index++)
            {
                if (Quotes.Contains(spoken[index]) &&
                    (index >= spoken.Length - 2 || (spoken[index + 1] != "me" && spoken[index + 1] != "us")))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>The text after a closing, also after two in one: "Thanks and best regards".</summary>
        public string? Closing(SignOffPhrase phrase, string text)
        {
            if (Matching(phrase.Text, text.TrimStart('¡')) is not { } after)
            {
                return null;
            }

            if (Matching(And, DropInline(after)) is not { } joined)
            {
                return after;
            }

            var second = DropInline(joined);
            foreach (var signOff in SignOffs)
            {
                if (signOff.Kind != SignOffKind.OrdinaryWord && Matching(signOff.Text, second) is { } rest)
                {
                    return rest;
                }
            }

            return after;
        }

        private static GreetingPhrase[] Plain(params string[] texts) => [.. texts.Select(text => new GreetingPhrase(text))];

        private static GreetingPhrase[] Formal(string[] texts, bool anyAddressee = false) =>
            [.. texts.Select(text => new GreetingPhrase(text, NeedsName: true, NeedsMark: true, AnyAddressee: anyAddressee))];

        private static SignOffPhrase[] Of(SignOffKind kind, params string[] texts) =>
            [.. texts.Select(text => new SignOffPhrase(text, kind))];

        private static FrozenSet<string> Words(params string[] words) => words.ToFrozenSet(StringComparer.Ordinal);

        private static readonly Phrases English = new()
        {
            Greetings = [.. Plain("good morning", "good afternoon", "good evening", "hi", "hello", "hey"), .. Formal(["dear"], anyAddressee: true)],
            Groups = ["everyone", "everybody", "all", "team", "folks", "guys", "there", "both", "ladies and gentlemen"],
            Titles = ["dr", "mr", "mrs", "ms", "miss", "prof", "professor", "rev"],
            SignOffs =
            [
                .. Of(SignOffKind.Thanks,
                    "thank you so much", "thank you very much", "thank you again", "thank you in advance",
                    "thank you, bye", "thank you bye", "thank you, goodbye", "thank you", "thanks so much",
                    "thanks very much", "thanks a lot", "thanks again", "thanks in advance", "thanks, bye",
                    "thanks bye", "thanks, goodbye", "many thanks", "with thanks", "thanks", "cheers"),
                .. Of(SignOffKind.Regards,
                    "with best regards", "with kind regards", "best regards", "kind regards",
                    "warm regards", "kindest regards", "warmest regards", "best wishes", "warm wishes", "regards"),
                .. Of(SignOffKind.Formal,
                    "yours sincerely", "yours truly", "sincerely", "all the best", "much appreciated", "respectfully"),
                .. Of(SignOffKind.OrdinaryWord, "best", "love", "lots of love", "warmly", "yours"),
                .. Of(SignOffKind.Goodbye,
                    "take care", "talk soon", "speak soon", "see you soon", "see you then", "see you there",
                    "see you tomorrow", "see you tonight", "see you later", "see you", "talk to you later",
                    "bye for now", "goodbye", "bye"),
            ],
            NotNames = Words(
                "i", "a", "an", "the", "this", "that", "these", "those", "it", "it's", "we", "you", "he",
                "she", "they", "my", "our", "your", "can", "could", "would", "will", "should", "do", "does",
                "did", "is", "are", "was", "were", "have", "has", "had", "what", "when", "where", "why",
                "how", "who", "if", "in", "on", "at", "for", "from", "to", "and", "but", "or", "so", "as",
                "just", "please", "thanks", "thank", "yes", "no", "not", "there", "here", "bye", "goodbye",
                "again", "me", "monday", "tuesday", "wednesday", "thursday", "friday", "saturday", "sunday"),
            And = "and",
            Joins = ["so", "and", "but"],
            Refusals = Words("no", "yes", "and", "or", "just"),
            Quotes = Words(
                "say", "says", "said", "saying", "tell", "tells", "told", "telling", "reply", "replies",
                "replied", "wrote", "shout", "shouted", "whisper", "whispered", "yell", "yelled", "answer",
                "answered", "give", "gives", "gave", "giving", "wish", "wished", "wishes", "waved", "toast",
                "called", "titled", "named", "labelled", "labeled", "caption", "song", "film", "movie",
                "word", "words", "phrase", "means", "spells", "repeat", "repeats", "repeated", "repeating"),
            OwnsClosing = Words(
                "a", "an", "the", "my", "our", "your", "his", "her", "its", "their", "this", "that",
                "these", "of", "with", "to", "for", "from", "at", "in", "on", "by", "but", "than", "as",
                "not", "nor", "only", "even", "is", "are", "was", "were", "be", "been", "big", "simple",
                "quick", "warm", "huge", "sincere", "heartfelt", "three", "we", "i", "they", "read",
                "reads", "text", "type", "typed", "write", "writes", "written", "sign", "signs", "signed",
                "sing", "sang", "name", "send", "sends", "sent", "pick", "picked", "choose", "chose",
                "chosen", "use", "used", "add", "added", "everyone", "everybody", "can", "could",
                "will", "would", "should", "may", "might", "must", "i'll", "we'll", "you'll", "they'll",
                "he'll", "she'll", "we'd", "i'd", "let's", "please", "always", "also", "really", "very",
                "quite", "so", "most", "then", "we've", "i've", "apologized", "apologised", "spoke",
                "under", "into", "onto", "upon", "without", "between", "against", "during", "behind",
                "toward", "towards", "via", "per", "both", "either", "neither", "each", "every", "any",
                "some", "no", "another", "such", "own", "much", "many", "more", "several", "two", "actual",
                "real", "proper", "special", "genuine", "public", "formal", "official", "massive", "brief",
                "separate", "extra", "little", "usual", "customary", "through", "about", "handwritten"),
            Signs = Words("sign", "signs", "signed", "signing", "ends", "ended", "closes", "closed"),
            TakesBest = Words(
                "work", "works", "worked", "fit", "fits", "suit", "suits", "suited", "like", "likes",
                "liked", "know", "knows", "do", "does", "did", "perform", "performs", "performed", "look",
                "looks", "looked", "sound", "sounds", "feel", "feels", "second", "next", "personal", "all",
                "prefer", "love", "loves", "enjoyed", "remember", "sell", "sells", "sold", "taste",
                "tastes", "try", "trying", "whichever", "whatever"),
            Sends = Words("send", "sends", "sent", "sending", "pass", "extend"),
            Brands = Words("buy", "western", "island", "actually", "story", "boston", "beacon", "capital"),
            Questions = ["can you", "can we", "can i", "could you", "could we", "could i", "would you", "will you", "do you", "did you", "have you", "are you"],
            Statements =
            [
                "i", "i'm", "i've", "i'd", "i'll", "we", "we're", "we've", "please", "thanks for",
                "thank you for", "just wanted", "the", "for the", "for our", "for your", "there is",
                "there are", "this is", "here is", "here are", "here's", "it's", "sorry", "let me", "let's",
            ],
            OtherQuestions =
            [
                "is the", "is there", "is it", "is this", "is that", "is your", "is our", "are the",
                "are there", "are they", "are these", "are those", "are we", "has the", "has anyone",
                "have we", "have they", "do we", "do they", "do i", "does the", "does that", "does this",
                "does it", "does anyone", "did the", "did we", "did they", "will the", "will we",
                "will they", "will it", "would it", "should i", "should we", "what is", "what's",
                "what are", "what time", "which one", "how many", "how much", "how do", "how is", "how are",
                "when is", "when are", "when does", "when do", "when can", "when will", "when should",
                "where is", "where are", "where can", "where should", "who is", "who's", "why is", "why are",
            ],
            OpenGroups = Words("everyone", "everybody", "team", "folks", "guys"),
        };

        private static readonly Phrases German = new()
        {
            Greetings =
            [
                .. Plain("guten morgen", "guten tag", "guten abend", "hallo", "hi", "hey", "moin", "servus"),
                .. Formal(["sehr geehrte", "sehr geehrter", "liebe", "lieber"]),
            ],
            Groups = ["zusammen", "alle", "ihr lieben", "ihr"],
            Titles = ["herr dr", "frau dr", "herr", "frau", "dr", "prof"],
            SignOffs =
            [
                .. Of(SignOffKind.Thanks,
                    "mit freundlichen grüßen", "mit besten grüßen", "freundliche grüße", "viele grüße",
                    "liebe grüße", "beste grüße", "herzliche grüße", "schöne grüße", "lg", "vg", "mfg",
                    "ganz liebe grüße", "viele liebe grüße", "gruß", "vielen dank im voraus", "vielen dank",
                    "danke dir", "danke schön", "danke"),
                .. Of(SignOffKind.Goodbye, "bis bald", "bis dann", "alles gute"),
            ],
            NotNames = Words(
                "ich", "wir", "du", "sie", "er", "es", "der", "die", "das", "ein", "eine", "kannst",
                "können", "könntest", "könnten", "ist", "sind", "was", "wann", "wo", "wie", "warum", "wer",
                "wenn", "in", "am", "im", "an", "auf", "für", "und", "aber", "oder", "bitte", "danke", "ja",
                "nein", "nicht", "hier", "heute", "morgen", "grüße", "tschüss", "montag", "dienstag",
                "mittwoch", "donnerstag", "freitag", "samstag", "sonntag"),
            And = "und",
            Joins = ["und", "aber", "also"],
            Refusals = Words("nein", "ja", "sagt", "sagte", "gesagt", "und", "oder", "nur", "ein", "eine", "einen"),
            Deadlines = Words("bis dann"),
            Questions = ["kannst du", "können wir", "können sie", "könntest du", "könnten wir", "könnten sie", "hast du", "haben sie"],
            Statements = ["ich", "wir", "bitte", "danke für", "vielen dank für"],
            LowercasesAfterGreeting = true,
            NoCommaAfterSignOff = true,
        };

        private static readonly Phrases French = new()
        {
            Greetings = [.. Plain("bonjour", "bonsoir", "salut", "coucou"), .. Formal(["cher", "chère", "chers", "chères"])],
            Groups = ["à toutes et à tous", "à tous", "à toutes", "tout le monde", "l'équipe"],
            Titles = ["m", "mme", "mlle", "monsieur", "madame", "mademoiselle", "docteur", "dr"],
            SignOffs =
            [
                .. Of(SignOffKind.Thanks,
                    "merci beaucoup", "merci d'avance", "merci encore", "encore merci", "merci",
                    "bien cordialement", "cordialement", "sincères salutations", "amicalement", "bien à vous",
                    "bien à toi"),
                .. Of(SignOffKind.Goodbye, "à bientôt", "à demain", "bonne journée", "bonne soirée", "bises"),
            ],
            NotNames = Words(
                "je", "j'ai", "tu", "il", "elle", "on", "nous", "vous", "ils", "elles", "le", "la", "les",
                "un", "une", "des", "ce", "cette", "c'est", "est", "peux", "peut", "pouvez", "pourrais",
                "pourriez", "que", "quoi", "quand", "où", "comment", "pourquoi", "qui", "si", "dans", "en",
                "pour", "et", "mais", "ou", "merci", "oui", "non", "ici", "lundi", "mardi", "mercredi",
                "jeudi", "vendredi", "samedi", "dimanche"),
            And = "et",
            Joins = ["et", "mais", "donc"],
            Refusals = Words("non", "oui", "dit", "et", "ou", "un", "mon", "mes", "nos", "juste"),
            Deadlines = Words("à demain"),
            Questions = ["peux-tu", "pouvez-vous", "peut-on", "pourrais-tu", "pourriez-vous", "est-ce que"],
            Statements = ["je", "j'ai", "nous", "merci pour"],
        };

        private static readonly Phrases Spanish = new()
        {
            Greetings =
            [
                .. Plain("buenos días", "buenas tardes", "buenas noches", "hola", "buenas"),
                .. Formal(["estimado", "estimada", "estimados", "estimadas", "querido", "querida", "queridos", "queridas"]),
            ],
            Groups = ["a todos", "a todas", "a todos y todas", "equipo", "todos"],
            Titles = ["señor", "señora", "sr", "sra", "srta", "lic", "ing", "prof", "doctor", "doctora", "dr", "dra", "don", "doña"],
            SignOffs =
            [
                .. Of(SignOffKind.Thanks,
                    "muchas gracias de antemano", "muchas gracias", "mil gracias", "gracias de antemano", "gracias",
                    "saludos cordiales", "un cordial saludo", "un saludo", "saludos", "atentamente", "cordialmente"),
                .. Of(SignOffKind.Goodbye, "un abrazo", "abrazos", "hasta pronto", "hasta luego", "hasta mañana"),
            ],
            NotNames = Words(
                "yo", "tú", "él", "ella", "nosotros", "ellos", "ellas", "usted", "ustedes", "el", "la",
                "los", "las", "un", "una", "esto", "esta", "este", "es", "son", "está", "puedes", "puede",
                "podrías", "podría", "podemos", "qué", "cuándo", "dónde", "cómo", "por", "quién", "si",
                "en", "para", "y", "pero", "o", "gracias", "sí", "no", "aquí", "te", "me", "lunes",
                "martes", "miércoles", "jueves", "viernes", "sábado", "domingo"),
            And = "y",
            Joins = ["y", "pero"],
            Refusals = Words("no", "sí", "dijo", "dice", "dicho", "y", "o", "un", "mis", "nuestros", "solo", "las", "los"),
            Deadlines = Words("hasta mañana"),
            Questions = ["puedes", "podemos", "podrías"],
            Statements = ["quería", "necesito", "gracias por"],
        };
    }
}
