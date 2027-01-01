using System.Collections.ObjectModel;
using System.Globalization;
using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.Core.Onboarding;

/// <summary>OS system language resolution, 101-language native greeting catalog, and smart language search for setup.</summary>
public static class SetupLanguageMetadata
{
    public static IReadOnlyList<string> WorldGreetings { get; } =
    [
        "Hello!",
        "¡Hola!",
        "Bonjour !",
        "Hallo!",
        "Ciao!",
        "Olá!",
        "こんにちは！",
        "안녕하세요!",
        "你好！",
        "Привет!",
        "مرحباً!",
        "नमस्ते!",
        "Merhaba!",
        "Xin chào!",
    ];

    private static readonly ReadOnlyDictionary<string, string> GreetingsByCode =
        new(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["af"] = "Hallo!",
            ["am"] = "ሰላም!",
            ["ar"] = "مرحباً!",
            ["as"] = "নমস্কাৰ!",
            ["az"] = "Salam!",
            ["ba"] = "Сәләм!",
            ["be"] = "Прывітанне!",
            ["bg"] = "Здравейте!",
            ["bn"] = "নমস্কার!",
            ["bo"] = "བཀྲ་ཤིས་བདེ་ལེགས།",
            ["br"] = "Demat!",
            ["bs"] = "Zdravo!",
            ["ca"] = "Hola!",
            ["cs"] = "Ahoj!",
            ["cy"] = "Helo!",
            ["da"] = "Hej!",
            ["de"] = "Hallo!",
            ["el"] = "Γεια σας!",
            ["en"] = "Hello!",
            ["en-gb"] = "Hello!",
            ["es"] = "¡Hola!",
            ["et"] = "Tere!",
            ["eu"] = "Kaixo!",
            ["fa"] = "سلام!",
            ["fi"] = "Hei!",
            ["fo"] = "Hey!",
            ["fr"] = "Bonjour !",
            ["gl"] = "Ola!",
            ["gu"] = "નમસ્તે!",
            ["ha"] = "Sannu!",
            ["haw"] = "Aloha!",
            ["he"] = "שלום!",
            ["hi"] = "नमस्ते!",
            ["hr"] = "Bok!",
            ["ht"] = "Bonjou!",
            ["hu"] = "Szia!",
            ["hy"] = "Բարև!",
            ["id"] = "Halo!",
            ["is"] = "Halló!",
            ["it"] = "Ciao!",
            ["ja"] = "こんにちは！",
            ["jw"] = "Halo!",
            ["ka"] = "გამარჯობა!",
            ["kk"] = "Сәлем!",
            ["km"] = "សួស្តី!",
            ["kn"] = "ನಮಸ್ಕಾರ!",
            ["ko"] = "안녕하세요!",
            ["la"] = "Salve!",
            ["lb"] = "Moien!",
            ["ln"] = "Mbote!",
            ["lo"] = "ສະບາຍດີ!",
            ["lt"] = "Labas!",
            ["lv"] = "Sveiki!",
            ["mg"] = "Salama!",
            ["mi"] = "Kia ora!",
            ["mk"] = "Здраво!",
            ["ml"] = "നമസ്കാരം!",
            ["mn"] = "Сайн байна уу!",
            ["mr"] = "नमस्कार!",
            ["ms"] = "Hai!",
            ["mt"] = "Bongu!",
            ["my"] = "မင်္ဂလာပါ!",
            ["ne"] = "नमस्ते!",
            ["nl"] = "Hallo!",
            ["nn"] = "Hei!",
            ["no"] = "Hei!",
            ["oc"] = "Adieu!",
            ["pa"] = "ਸਤ ਸ੍ਰੀ ਅਕਾਲ!",
            ["pl"] = "Cześć!",
            ["ps"] = "سلام!",
            ["pt"] = "Olá!",
            ["ro"] = "Salut!",
            ["ru"] = "Привет!",
            ["sa"] = "नमस्ते!",
            ["sd"] = "سلام!",
            ["si"] = "ආයුබෝවන්!",
            ["sk"] = "Ahoj!",
            ["sl"] = "Živjo!",
            ["sn"] = "Mhoro!",
            ["so"] = "Salaan!",
            ["sq"] = "Përshëndetje!",
            ["sr"] = "Здраво!",
            ["su"] = "Halo!",
            ["sv"] = "Hej!",
            ["sw"] = "Habari!",
            ["ta"] = "வணக்கம்!",
            ["te"] = "నమస్కారం!",
            ["tg"] = "Салом!",
            ["th"] = "สวัสดี!",
            ["tk"] = "Salam!",
            ["tl"] = "Kumusta!",
            ["tr"] = "Merhaba!",
            ["tt"] = "Сәлам!",
            ["uk"] = "Привіт!",
            ["ur"] = "سلام!",
            ["uz"] = "Salom!",
            ["vi"] = "Xin chào!",
            ["yi"] = "שלום־עליכם!",
            ["yo"] = "Báwo!",
            ["yue"] = "你好！",
            ["zh"] = "你好！",
        });

    public const string EnglishPracticeLine = "Um, I think we should, uh, meet tomorrow morning.";

    private static readonly ReadOnlyDictionary<string, string> PracticeLinesByCode =
        new(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["af"] = "“Uhm, ek dink ons moet, uh, mekaar môreoggend sien.”", // Afrikaans
            ["am"] = "«እም፣ ነገ ጠዋት፣ እ…፣ ብንገናኝ ጥሩ ይመስለኛል።»", // Amharic
            ["ar"] = "«أمم، أعتقد أن علينا، يعني، أن نلتقي صباح الغد.»", // Arabic
            ["as"] = "“উম, মই ভাবোঁ আমি, আ…, কাইলৈ পুৱা লগ হোৱা উচিত।”", // Assamese
            ["az"] = "«Hmm, məncə, biz, eee, sabah səhər görüşməliyik.»", // Azerbaijani
            ["ba"] = "«Мм, минеңсә, беҙгә, э-э, иртәгә иртән осрашырға кәрәк.»", // Bashkir
            ["be"] = "«Эм, я думаю, нам трэба, э-э, сустрэцца заўтра раніцай.»", // Belarusian
            ["bg"] = "„Ъм, мисля, че трябва, ъъ, да се срещнем утре сутринта.“", // Bulgarian
            ["bn"] = "“উম, আমার মনে হয় আমাদের, ইয়ে, কাল সকালে দেখা করা উচিত।”", // Bengali
            ["bo"] = "“ཨཱ། ང་ཚོ་ཨེ་ནི་སང་ཉིན་ཞོགས་པ་ཐུག་ན་ཡག་པོ་འདུག་བསམ་གྱི་འདུག”", // Tibetan
            ["br"] = "«\u00A0Euh, d’am soñj e tlefemp, euh, en em gavout warc’hoazh vintin.\u00A0»", // Breton
            ["bs"] = "„Hm, mislim da bismo se trebali, ovaj, naći sutra ujutro.“", // Bosnian
            ["ca"] = "«Ehm, crec que, eh, hauríem de quedar demà al matí.»", // Catalan
            ["cs"] = "„Hmm, myslím, že bychom se měli, eee, sejít zítra ráno.“", // Czech
            ["cy"] = "“Ym, dw i’n meddwl y dylen ni, ym, gwrdd bore fory.”", // Welsh
            ["da"] = "»Øh, jeg synes, vi skal, øhm, mødes i morgen tidlig.«", // Danish
            ["de"] = "„Ähm, ich glaube, wir sollten uns, äh, morgen früh treffen.“", // German
            ["el"] = "«Εμ, νομίζω ότι πρέπει, εε, να βρεθούμε αύριο το πρωί.»", // Greek
            ["en"] = "Um, I think we should, uh, meet tomorrow morning.", // English
            ["en-gb"] = "Um, I think we should, uh, meet tomorrow morning.", // English (UK)
            ["es"] = "«Eh, creo que deberíamos, eh, reunirnos mañana por la mañana.»", // Spanish
            ["et"] = "„Ee, ma arvan, et me peaksime, ää, homme hommikul kokku saama.“", // Estonian
            ["eu"] = "“Ba, uste dut, ee, bihar goizean elkartu beharko genukeela.”", // Basque
            ["fa"] = "«اِمم، فکر می‌کنم باید، اِ…، فردا صبح همدیگه رو ببینیم.»", // Persian
            ["fi"] = "”Öö, mun mielestä meidän pitäis, tota, nähdä huomenna aamulla.”", // Finnish
            ["fo"] = "“Øhm, eg haldi, at vit skulu, øh, hittast tíðliga í morgin.”", // Faroese
            ["fr"] = "«\u00A0Hum, je pense qu’on devrait, euh, se retrouver demain matin.\u00A0»", // French
            ["gl"] = "“Ehm, creo que deberiamos, eh, quedar mañá pola mañá.”", // Galician
            ["gu"] = "“હમ્મ, મને લાગે છે કે આપણે, અ…, કાલે સવારે મળવું જોઈએ.”", // Gujarati
            ["ha"] = "“Hmm, ina ganin, eee, ya kamata mu haɗu gobe da safe.”", // Hausa
            ["haw"] = "“ʻŪ, manaʻo au, ʻē, e hui kākou i ke kakahiaka ʻapōpō.”", // Hawaiian
            ["he"] = "“אממ, נראה לי שכדאי שניפגש, אה, מחר בבוקר.”", // Hebrew
            ["hi"] = "“हम्म, मुझे लगता है कि हमें, अ…, कल सुबह मिलना चाहिए।”", // Hindi
            ["hr"] = "„Hm, mislim da bismo se trebali, ovaj, naći sutra ujutro.“", // Croatian
            ["ht"] = "“Emm, mwen panse nou ta dwe, ee, rankontre demen maten.”", // Haitian Creole
            ["hu"] = "„Ööö, szerintem, hmm, holnap reggel kéne találkoznunk.”", // Hungarian
            ["hy"] = "«Ըմ, կարծում եմ, որ մենք, ըըը, պետք է վաղը առավոտյան հանդիպենք։»", // Armenian
            ["id"] = "“Emm, menurut saya kita, eee, sebaiknya ketemu besok pagi.”", // Indonesian
            ["is"] = "„Öö, ég held að við ættum að hittast, sko, í fyrramálið.“", // Icelandic
            ["it"] = "«Mmm, penso che dovremmo, ehm, vederci domani mattina.»", // Italian
            ["ja"] = "「えーと、明日の朝、あのー、会ったほうがいいと思います。」", // Japanese
            ["jw"] = "“Emm, miturutku apike awake dhewe, eee, ketemu sesuk esuk.”", // Javanese
            ["ka"] = "„მმმ, ვფიქრობ, რომ, ისა, ხვალ დილით უნდა შევხვდეთ.“", // Georgian
            ["kk"] = "«Ммм, менің ойымша, біз, э-э, ертең таңертең кездесуіміз керек.»", // Kazakh
            ["km"] = "«អឹម ខ្ញុំគិតថាយើងគួរតែ អឺ ជួបគ្នានៅព្រឹកស្អែក។»", // Khmer
            ["kn"] = "“ಅಂ, ನಾವು, ಅ…, ನಾಳೆ ಬೆಳಿಗ್ಗೆ ಭೇಟಿಯಾಗಬೇಕು ಅಂತ ನನಗೆ ಅನ್ಸುತ್ತೆ.”", // Kannada
            ["ko"] = "“음, 우리 내일 아침에, 어, 만나는 게 좋을 것 같아요.”", // Korean
            ["la"] = "“Ehem, puto nos, hm, cras mane convenire debere.”", // Latin
            ["lb"] = "„Äh, ech mengen, mir sollten eis, ähm, muer de Moien treffen.“", // Luxembourgish
            ["ln"] = "“Mmm, nakanisi tosengeli, e…, kokutana lobi na ntongo.”", // Lingala
            ["lo"] = "“ອືມ ຂ້ອຍຄິດວ່າເຮົາຄວນ ເອີ ພໍ້ກັນມື້ອື່ນຕອນເຊົ້າ”", // Lao
            ["lt"] = "„Ee, manau, kad turėtume, mm, susitikti rytoj ryte.“", // Lithuanian
            ["lv"] = "„Ēē, man liekas, mums vajadzētu, nu, satikties rīt no rīta.“", // Latvian
            ["mg"] = "“Mmm, heveriko fa tokony, ee, hihaona rahampitso maraina isika.”", // Malagasy
            ["mi"] = "“Ā, ki tōku whakaaro, me tūtaki tātou, ē, āpōpō i te ata.”", // Māori
            ["mk"] = "„Ммм, мислам дека треба, еее, да се сретнеме утре наутро.“", // Macedonian
            ["ml"] = "“ഉം, നമ്മൾ, അ…, നാളെ രാവിലെ കാണണമെന്ന് എനിക്ക് തോന്നുന്നു.”", // Malayalam
            ["mn"] = "“Ммм, бид, ээ, маргааш өглөө уулзах хэрэгтэй гэж бодож байна.”", // Mongolian
            ["mr"] = "“अं, मला वाटतं आपण, अ…, उद्या सकाळी भेटायला हवं.”", // Marathi
            ["ms"] = "“Emm, saya rasa kita patut, err, berjumpa esok pagi.”", // Malay
            ["mt"] = "“Mmm, naħseb li għandna, ehm, niltaqgħu għada filgħodu.”", // Maltese
            ["my"] = "“အင်း၊ မနက်ဖြန် မနက်၊ အဲ၊ တွေ့သင့်တယ်လို့ ထင်တယ်။”", // Burmese
            ["ne"] = "“उम, मलाई लाग्छ हामीले, अ…, भोलि बिहान भेट्नुपर्छ।”", // Nepali
            ["nl"] = "“Eh, ik denk dat we, ehm, morgenochtend moeten afspreken.”", // Dutch
            ["nn"] = "«Ehm, eg trur vi burde, eh, møtast i morgon tidleg.»", // Norwegian Nynorsk
            ["no"] = "«Eh, jeg tror vi burde, ehm, møtes i morgen tidlig.»", // Norwegian Bokmål
            ["oc"] = "«\u00A0Mmm, pensi que nos caldriá, èh, nos trobar deman de matin.\u00A0»", // Occitan
            ["pa"] = "“ਉਮ, ਮੈਨੂੰ ਲੱਗਦਾ ਹੈ ਕਿ ਸਾਨੂੰ, ਅ…, ਕੱਲ੍ਹ ਸਵੇਰੇ ਮਿਲਣਾ ਚਾਹੀਦਾ ਹੈ।”", // Punjabi
            ["pl"] = "„Yyy, myślę, że powinniśmy się, eee, spotkać jutro rano.”", // Polish
            ["ps"] = "«امم، زما په خیال، موږ باید، اَ…، سبا سهار سره ووینو.»", // Pashto
            ["pt"] = "“Hum, acho que deveríamos, ãh, nos encontrar amanhã de manhã.”", // Portuguese
            ["ro"] = "„Mmm, cred că ar trebui, ăăă, să ne vedem mâine dimineață.”", // Romanian
            ["ru"] = "«Эм, я думаю, нам надо, э-э, встретиться завтра утром.»", // Russian
            ["sa"] = "“अम्, मन्ये वयं, अ…, श्वः प्रातः मिलेम।”", // Sanskrit
            ["sd"] = "«امم، منهنجي خيال ۾ اسان کي، آ…، سڀاڻي صبح ملڻ گهرجي.»", // Sindhi
            ["si"] = "“ම්ම්, මට හිතෙන්නේ අපි, අ…, හෙට උදේ හමුවෙන්න ඕනේ.”", // Sinhala
            ["sk"] = "„Hmm, myslím, že by sme sa mali, eee, stretnúť zajtra ráno.“", // Slovak
            ["sl"] = "»Eee, mislim, da bi se morali, hmm, dobiti jutri zjutraj.«", // Slovenian
            ["sn"] = "“Mmm, ndinofunga kuti tinofanira, aaa, kusangana mangwana mangwanani.”", // Shona
            ["so"] = "“Ee, waxaan filayaa inaynu, ee…, kulanno berri subax.”", // Somali
            ["sq"] = "“Ëm, mendoj se duhet, ëëë, të takohemi nesër në mëngjes.”", // Albanian
            ["sr"] = "„Хм, мислим да би требало да се, овај, нађемо сутра ујутру.“", // Serbian
            ["su"] = "“Euh, sigana urang kudu, emh, papanggih isukan isuk-isuk.”", // Sundanese
            ["sv"] = "”Öh, jag tycker att vi borde, eh, ses i morgon bitti.”", // Swedish
            ["sw"] = "“Mmm, nadhani tunapaswa, yaani, kukutana kesho asubuhi.”", // Swahili
            ["ta"] = "“ம்ம், நாம, வந்து, நாளைக்கு காலையில சந்திக்கணும்னு நினைக்கிறேன்.”", // Tamil
            ["te"] = "“మ్మ్, మనం, అ…, రేపు ఉదయం కలిస్తే బాగుంటుందని అనిపిస్తోంది.”", // Telugu
            ["tg"] = "«Ммм, ба фикрам, мо бояд, э-э, пагоҳ саҳар вохӯрем.»", // Tajik
            ["th"] = "“เอ่อ คิดว่าเรา อืม น่าจะเจอกันพรุ่งนี้เช้านะ”", // Thai
            ["tk"] = "“Hmm, meniň pikirimçe, biz, e-e, ertir irden duşuşmaly.”", // Turkmen
            ["tl"] = "“Ah, sa tingin ko, ano, dapat tayong magkita bukas ng umaga.”", // Tagalog
            ["tr"] = "“Iıı, bence yarın sabah, eee, buluşmalıyız.”", // Turkish
            ["tt"] = "«Мм, минемчә, безгә, э-э, иртәгә иртән очрашырга кирәк.»", // Tatar
            ["uk"] = "«Ем, я думаю, нам треба, е-е, зустрітися завтра вранці.»", // Ukrainian
            ["ur"] = "“اممم، میرا خیال ہے کہ ہمیں، آ…، کل صبح ملنا چاہیے۔”", // Urdu
            ["uz"] = "“Hmm, menimcha, biz, e-e, ertaga ertalab uchrashishimiz kerak.”", // Uzbek
            ["vi"] = "“Ừm, tôi nghĩ là chúng ta, ờ, nên gặp nhau sáng mai.”", // Vietnamese
            ["yi"] = "„עם, איך מיין, מיר דאַרפֿן, ע…, זיך טרעפֿן מאָרגן אין דער פֿרי.“", // Yiddish
            ["yo"] = "“Mmm, mo rò pé ó yẹ ká pàdé, ẹ̀ẹ̀, ní àárọ̀ ọ̀la.”", // Yoruba
            ["yue"] = "「嗯，我覺得我哋，呃，聽朝見面好啲。」", // Cantonese
            ["zh"] = "“嗯，我觉得我们，呃，明天早上见个面吧。”", // Chinese (Mandarin)
        });

    private static readonly ReadOnlyDictionary<string, string[]> SearchAliasesByCode =
        new(new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["en"] = ["american", "usa", "us english"],
            ["en-gb"] = ["british", "uk", "united kingdom", "uk english", "great britain"],
            ["zh"] = ["mandarin", "putonghua", "chinese", "zhongwen"],
            ["yue"] = ["cantonese", "hong kong", "guangdonghua"],
            ["fa"] = ["farsi", "persian", "iran"],
            ["es"] = ["castilian", "castellano", "espanol"],
            ["fr"] = ["francais"],
            ["de"] = ["deutsch", "german"],
            ["pt"] = ["portugues", "brazil", "brazilian", "brasil"],
            ["no"] = ["bokmal", "nb", "norsk"],
            ["nn"] = ["nynorsk", "norwegian nynorsk"],
            ["he"] = ["iw", "ivrit"],
            ["id"] = ["in", "bahasa"],
            ["jw"] = ["jv", "javanese"],
            ["tl"] = ["filipino", "fil", "tagalog"],
            ["nl"] = ["flemish", "holland"],
            ["ja"] = ["nihongo"],
            ["ko"] = ["hangul", "hangugeo"],
            ["cs"] = ["cestina", "chech", "cz"],
            ["pl"] = ["polski"],
            ["uk"] = ["ukrainian", "ukranian"],
        });

    private static readonly CompareInfo InvariantCompare = CultureInfo.InvariantCulture.CompareInfo;

    public static string? ResolveSystemLanguageCode(CultureInfo? uiCulture = null)
    {
        var current = uiCulture ?? CultureInfo.CurrentUICulture;
        while (current is not null && !Equals(current, CultureInfo.InvariantCulture))
        {
            if (ResolveSystemLanguageCode(current.Name) is { } matched)
            {
                return matched;
            }

            current = current.Parent;
        }

        return null;
    }

    public static string? ResolveSystemLanguageCode(string? cultureOrLocaleName)
    {
        if (string.IsNullOrWhiteSpace(cultureOrLocaleName))
        {
            return null;
        }

        var normalized = cultureOrLocaleName.Trim().Replace('_', '-').ToLowerInvariant();
        if (normalized == LanguageCatalog.AutomaticCode)
        {
            return null;
        }

        if (normalized == LanguageCatalog.EnglishUkCode || normalized.StartsWith("en-gb-", StringComparison.Ordinal))
        {
            return LanguageCatalog.EnglishUkCode;
        }

        var mappedLegacy = normalized switch
        {
            "yue" or "zh-hk" or "zh-yue" or "zh-hant-hk" or "zh-mo" => "yue",
            "nb" => "no",
            "iw" => "he",
            "in" => "id",
            "jv" => "jw",
            "fil" => "tl",
            _ when normalized.StartsWith("nb-", StringComparison.Ordinal) => "no",
            _ when normalized.StartsWith("iw-", StringComparison.Ordinal) => "he",
            _ when normalized.StartsWith("in-", StringComparison.Ordinal) => "id",
            _ when normalized.StartsWith("jv-", StringComparison.Ordinal) => "jw",
            _ when normalized.StartsWith("fil-", StringComparison.Ordinal) => "tl",
            _ => null,
        };
        if (mappedLegacy is not null)
        {
            return mappedLegacy;
        }

        if (LanguageCatalog.TryGetEntry(normalized, out var entry))
        {
            return entry.Code;
        }

        return null;
    }

    public static string GetGreeting(string? languageCode, CultureInfo? fallbackUiCulture = null)
    {
        if (!string.IsNullOrWhiteSpace(languageCode) &&
            !string.Equals(languageCode.Trim(), LanguageCatalog.AutomaticCode, StringComparison.OrdinalIgnoreCase))
        {
            if (GreetingsByCode.TryGetValue(languageCode.Trim(), out var directGreeting))
            {
                return directGreeting;
            }

            if (LanguageCatalog.TryGetEntry(languageCode, out var entry) &&
                GreetingsByCode.TryGetValue(entry.Code, out var mappedGreeting))
            {
                return mappedGreeting;
            }
        }

        var resolvedSystem = ResolveSystemLanguageCode(fallbackUiCulture);
        if (resolvedSystem is not null && GreetingsByCode.TryGetValue(resolvedSystem, out var systemGreeting))
        {
            return systemGreeting;
        }

        return "Hello!";
    }

    public static bool HasGreetingFor(string code) =>
        !string.IsNullOrWhiteSpace(code) && GreetingsByCode.ContainsKey(code.Trim());

    public static bool HasPracticeLineFor(string code) =>
        !string.IsNullOrWhiteSpace(code) && PracticeLinesByCode.ContainsKey(code.Trim());

    public static string GetPracticeLine(string? languageCode, CultureInfo? fallbackUiCulture = null)
    {
        if (!string.IsNullOrWhiteSpace(languageCode) &&
            !string.Equals(languageCode.Trim(), LanguageCatalog.AutomaticCode, StringComparison.OrdinalIgnoreCase))
        {
            var trimmed = languageCode.Trim();
            if (PracticeLinesByCode.TryGetValue(trimmed, out var directLine))
            {
                return directLine;
            }

            if (ResolveSystemLanguageCode(trimmed) is { } resolved &&
                PracticeLinesByCode.TryGetValue(resolved, out var resolvedLine))
            {
                return resolvedLine;
            }

            if (LanguageCatalog.TryGetEntry(trimmed, out var entry) &&
                PracticeLinesByCode.TryGetValue(entry.Code, out var catalogLine))
            {
                return catalogLine;
            }

            var separator = trimmed.IndexOfAny(['-', '_']);
            if (separator > 0)
            {
                var baseCode = trimmed[..separator];
                if (PracticeLinesByCode.TryGetValue(baseCode, out var baseLine))
                {
                    return baseLine;
                }

                if (ResolveSystemLanguageCode(baseCode) is { } resolvedBase &&
                    PracticeLinesByCode.TryGetValue(resolvedBase, out var resolvedBaseLine))
                {
                    return resolvedBaseLine;
                }
            }
        }

        var systemCode = ResolveSystemLanguageCode(fallbackUiCulture);
        if (systemCode is not null && PracticeLinesByCode.TryGetValue(systemCode, out var systemLine))
        {
            return systemLine;
        }

        return EnglishPracticeLine;
    }

    public static IReadOnlyList<LanguageEntry> SearchPickerEntries(string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return LanguageCatalog.PickerEntries;
        }

        var trimmed = query.Trim();
        return LanguageCatalog.PickerEntries
            .Where(entry => MatchesQuery(entry, trimmed))
            .ToArray();
    }

    public static bool MatchesQuery(LanguageEntry entry, string? query)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (string.IsNullOrWhiteSpace(query))
        {
            return true;
        }

        var trimmed = query.Trim();
        // Outside English the rows show translated names, so those are searched too.
        if (Loc.Language != LocCatalog.English.Language && LanguageScreenNames.Matches(entry, trimmed, Loc.Current))
        {
            return true;
        }

        const CompareOptions options = CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace;
        if (InvariantCompare.IndexOf(entry.EnglishName, trimmed, options) >= 0 ||
            InvariantCompare.IndexOf(entry.NativeName, trimmed, options) >= 0 ||
            InvariantCompare.IndexOf(entry.Code, trimmed, options) >= 0)
        {
            return true;
        }

        if (SearchAliasesByCode.TryGetValue(entry.Code, out var aliases))
        {
            foreach (var alias in aliases)
            {
                if (InvariantCompare.IndexOf(alias, trimmed, options) >= 0)
                {
                    return true;
                }
            }
        }

        return false;
    }
}
