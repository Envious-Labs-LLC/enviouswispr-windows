# German, French and Spanish: words and voice

For everyone who adds or changes a sentence in these tables. The tables are the JSON files in this folder.

## How a sentence is written

- C#: `Loc.T("The English sentence.")`, `Loc.Format("Sent to {0}.", name)`, `Loc.Plural(count, "{0} file", "{0} files")`.
- XAML: `Text="{l:T Text='...'}"` with `xmlns:l="using:EnviousWispr.App.Localization"`. A sentence with an
  apostrophe or braces takes the element form: `<TextBlock.Text><l:T Text="Don't ..." /></TextBlock.Text>`.
- The argument is always a literal. Write one whole sentence, never pieces joined together.
- A translated text never goes into a decision, a log, a model prompt or stored data.
- One row per sentence in one table: `en`, `de`, `es`, `fr`, and `context` only where one English word needs
  two translations. A sentence used by two parts of the app lives in `shared.json`.

## Voice

| Language | Address | Buttons |
|---|---|---|
| German | du | infinitive ("Datei öffnen") |
| French | vous | infinitive |
| Spanish (one neutral Spanish) | tú | infinitive |

Spanish says one thing one way for an error: "No se pudo ..." and the simple past ("rechazó", "no se guardó"),
not "No se ha podido". Congratulations are "¡Felicidades!".

French writes "Retouche IA" with a capital only where it is the page's name or the first word; inside a sentence
it is "retouche IA".

French puts a non-breaking space (U+00A0) before `: ; ? !` and inside `« »`, and writes the apostrophe `’`.
Quote another control by its exact label in the same language: „…“ in German, « … » in French, «…» in Spanish.
Spanish quotes are always «…», also around a word or a name, never “…”, even where the macOS sentence has them.

## Never translated

The app's name, product and provider names, language names in their own language, words the app listens for or
reads from a file (spoken commands, CSV headers, emoji names), and text sent to a model.

## One term, one wording

| English | German | French | Spanish |
|---|---|---|---|
| API key | API-Schlüssel | clé API | clave de API |
| app | App | app | app (Windows' own names keep "aplicaciones" and "applications") |
| PC | PC | PC | PC, never "equipo" or "ordenador" |
| Live Preview | Live-Vorschau | Aperçu en direct | Vista previa en tiempo real |
| Model ID | Modell-ID | ID du modèle | ID del modelo |
| About you | Über dich | À propos de vous | Sobre ti |
| video | Video | vidéo | vídeo (as the Mac app mostly writes it) |

## Words for Windows itself: say what the person's Windows shows

| English | German | French | Spanish |
|---|---|---|---|
| Settings (Windows) | Einstellungen | Paramètres | Configuración |
| Apps (section of Settings) | Apps | Applications | Aplicaciones |
| Startup apps (page) | Autostart | Démarrage | Inicio |
| Task Manager | Task-Manager | Gestionnaire des tâches | Administrador de tareas |
| Taskbar | Taskleiste | barre des tâches | barra de tareas |
| Start menu | Startmenü | menu Démarrer | menú Inicio |
| Notification area | Infobereich | barre d’état système | bandeja del sistema |
| File Explorer | Explorer | Explorateur de fichiers | Explorador de archivos |
| Recycle Bin (*) | Papierkorb | Corbeille | Papelera de reciclaje |
| Run as administrator (*) | Als Administrator ausführen | Exécuter en tant qu’administrateur | Ejecutar como administrador |
| Privacy & security (*) | Datenschutz und Sicherheit | Confidentialité et sécurité | Privacidad y seguridad |
| Credential Manager (*) | Anmeldeinformationsverwaltung | Gestionnaire d’identification | Administrador de credenciales |
| Save (a button) | Speichern | Enregistrer | Guardar |

(*) Not yet confirmed on a Microsoft page in that language; confirm before first use. The other rows were read on
support.microsoft.com (2026-12-31); the Startup apps page names come from the links that open it there.

## Keys: what is printed on the keyboard

| English | German | French | Spanish |
|---|---|---|---|
| Ctrl | Strg | Ctrl | Ctrl |
| Shift | Umschalt | Maj | Mayús |
| Alt | Alt | Alt | Alt |
| Delete | Entf | Suppr | Supr |
| Enter | Eingabe | Entrée | Intro |
| Space | Leertaste | Espace | Espacio |
| Esc | Esc | Échap | Esc |

A side follows the key: "Strg rechts", "Ctrl droite", "Ctrl derecha" (Spanish says derecha and izquierda, as on
Microsoft’s "Mayús derecha"). The right Alt key is "AltGr" in all three, which is what those keyboards print.

"Press Ctrl+V" is "Drücke Strg+V". The name of a shortcut the person CHOSE comes from
`Core/Input/HotkeyGestureText.cs`; never translate it inside a sentence. What `HotkeyGesture.ToString` writes is
the saved form and stays English.

Read on Microsoft's keyboard shortcut pages (2026-12-31), which are partly machine translated: they write
"Eingabetaste" for the German Enter key, "barre d’espace" for the French Space bar, and "Entrar" and "barra
espaciadora" in Spanish, where the keyboard prints "Intro" and the key is called "Espacio" here.

## Words for our own pages: the same as EnviousWispr on macOS

One product, one voice: our own "Settings" is "Einstellungen" / "Réglages" / "Ajustes", even though Windows
says "Paramètres" and "Configuración" for its own.

| English | German | French | Spanish |
|---|---|---|---|
| AI Polish | KI-Nachbearbeitung | Retouche IA | Pulido con IA |
| Dictation | Diktat | Dictée | Dictado |
| Dictionary | Wörterbuch | Dictionnaire | Diccionario |
| Your Words | Deine Wörter | Vos mots | Tus palabras |
| Speaker (a person talking, not a loudspeaker) | Sprecher | Intervenant | Participante |
| History | Verlauf | Historique | Historial |
| Meetings | Meetings | Réunions | Reuniones |
| Push to Talk | Zum Sprechen drücken | Appuyer pour parler | Pulsar para hablar |
| Hands-free | Freihändig | Mains libres | Manos libres |
| Vocabulary Packs | Wortschatzpakete | Lexiques | Vocabularios |
| Snippets | Textbausteine | Extraits de texte | Fragmentos de texto |
| Recording keybind | Tastenkürzel für Aufnahme | Raccourci d’enregistrement | Atajo de grabación |
| App language | App-Sprache | Langue de l’app | Idioma de la app |
| Polish (the language) | Polnisch | Polonais | Polaco |
| Privacy | Datenschutz | Confidentialité | Privacidad |
| Backup | Sicherung | Sauvegarde | Copia de seguridad |
| Delete all EnviousWispr data | Alle EnviousWispr-Daten löschen | Supprimer toutes les données EnviousWispr | Eliminar todos los datos de EnviousWispr |
| Import | Importieren | Importer | Importar |
| Engine | Engine | Moteur | Motor |
| Mic is on (label before the choice of the input socket, "Input 1", not a switch) | Mikrofoneingang | Entrée du micro | Entrada del micrófono |

Where a sentence is the same as one on macOS, copy that translation word for word, then check it against this
page: names of Apple things, "Mac", and the few French lines there that say "tu" are not copied.

## Checking

A second model reads every translation against this page, and every page is checked on a picture. A sentence
that makes a promise (privacy, deleting, cost, licence) is checked a third time. No translation here has been
reviewed by a native speaker; do not say that one has.
