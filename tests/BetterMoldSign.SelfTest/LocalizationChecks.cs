using System.Globalization;
using System.Net;
using System.Resources;
using BetterMoldSign.Core;
using BetterMoldSign.WinUI;
using BetterMoldSign.Server;

internal static class LocalizationChecks
{
    public static void Run()
    {
        CultureInfo original = CultureInfo.CurrentUICulture;
        CultureInfo? originalDefault = CultureInfo.DefaultThreadCurrentUICulture;
        try
        {
            CheckLanguageApi();
            CheckResourceCatalog();
            CheckServerOptions();
            CheckProfilePersistence();
            CheckViewModelPreference();
            CheckConsentLanguage();
        }
        finally
        {
            AppText.SetLanguage("en");
            CultureInfo.CurrentUICulture = original;
            CultureInfo.DefaultThreadCurrentUICulture = originalDefault;
        }
        Console.WriteLine("Localization checks passed: en/ro/ru catalog, whitespace and placeholder parity, fallback, SQLite persistence, and language-first view model behavior.");
    }

    private static void CheckLanguageApi()
    {
        AppText.SetLanguage("en");
        Check(AppText.Language == "en", "The default language is not English.");
        Check(AppText.Text("Cancel") == "Cancel", "English lookup must return the resource text.");
        Check(AppText.Text("Unknown key test") == "Unknown key test", "Unknown keys must fall back to the English input.");
        Check(AppText.Text("totally unknown lowercase") == "totally unknown lowercase", "Unknown lowercase keys must fall back verbatim.");
        Check(AppText.Text("server stopped") == "server stopped", "English UI literals must keep their original capitalization.");
        AppText.SetLanguage("ro");
        Check(AppText.Language == "ro" && CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ro", "SetLanguage did not apply Romanian culture.");
        Check(AppText.Text("Cancel") == "Anulează", "Romanian translation for a common word is missing.");
        Check(AppText.Format("Page {0} of {1}", 2, 5) == "Pagina 2 din 5", "Romanian format lookup or placeholders failed.");
        AppText.SetLanguage("ru");
        Check(AppText.Language == "ru" && CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ru", "SetLanguage did not apply Russian culture.");
        Check(AppText.Text("Cancel") == "Отмена", "Russian translation for a common word is missing.");
        Check(AppText.Text("server stopped") == "Сервер остановлен", "The lowercase tray status does not use its capitalized resource.");
        foreach (string invalid in new[] { "fr", "", "EN", "romanian" })
        {
            try { AppText.SetLanguage(invalid); throw new InvalidOperationException("An unsupported language code was accepted: '" + invalid + "'."); }
            catch (ArgumentException) { }
        }
    }

    private static void CheckResourceCatalog()
    {
        AppText.SetLanguage("en");
        var manager = new ResourceManager("BetterMoldSign.Core.Localization.Strings", typeof(AppText).Assembly);
        using var english = manager.GetResourceSet(CultureInfo.InvariantCulture, createIfNotExists: true, tryParents: false);
        Check(english is not null, "The neutral English resource set is missing.");
        var neutral = new HashSet<string>(StringComparer.Ordinal);
        foreach (System.Collections.DictionaryEntry entry in english!)
        {
            neutral.Add((string)entry.Key);
            Check(string.Equals(entry.Value?.ToString(), (string)entry.Key, StringComparison.Ordinal),
                "The neutral value must equal its English key exactly: '" + entry.Key + "'.");
        }
        Check(AppText.Text(" bytes") == " bytes" && AppText.Text("   Expires: ") == "   Expires: ", "Neutral values must keep their leading spaces.");
        Check(AppText.Text("Settings and all signature profiles share one database:\n").EndsWith('\n'), "Neutral values must keep trailing newlines.");
        Check(neutral.Contains("Language") && neutral.Contains("The language could not be saved: {0}"), "Core language keys are missing from the English catalog.");
        foreach (string code in new[] { "ro", "ru" })
        {
            using var set = manager.GetResourceSet(CultureInfo.GetCultureInfo(code), createIfNotExists: true, tryParents: false);
            Check(set is not null, "The satellite resource set for '" + code + "' is missing.");
            int translated = 0;
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (System.Collections.DictionaryEntry entry in set!)
            {
                string key = (string)entry.Key;
                Check(keys.Add(key), "Duplicate translation key: '" + key + "'.");
                Check(neutral.Contains(key), "The '" + code + "' catalog contains an orphan key: '" + key + "'.");
                Check(!string.IsNullOrWhiteSpace(entry.Value?.ToString()), "The '" + code + "' catalog contains an empty value for '" + key + "'.");
                if (!string.Equals(entry.Value?.ToString(), key, StringComparison.Ordinal)) translated++;
                Check(Placeholders(entry.Value?.ToString() ?? "").SequenceEqual(Placeholders(key)),
                    "The '" + code + "' translation of '" + key + "' changed its placeholders.");
                if (Placeholders(key).Length > 0)
                    _ = System.Text.CompositeFormat.Parse(entry.Value!.ToString()!);
            }
            Check(keys.SetEquals(neutral), "The '" + code + "' catalog is incomplete.");
            Check(translated > 300, "The '" + code + "' catalog translates too few strings (" + translated + ").");
        }
        AppText.SetLanguage("ro");
        Check(AppText.Text(" bytes") == " octeți", "The Romanian byte suffix lost its leading space.");
        Check(AppText.Text("   Expires: ").StartsWith("   "), "The Romanian expiry label lost its leading spaces.");
        Check(AppText.Text("Settings and all signature profiles share one database:\n").EndsWith('\n'), "The Romanian database label lost its trailing newline.");
        AppText.SetLanguage("ru");
        Check(AppText.Text(" bytes") == " байт", "The Russian byte suffix lost its leading space.");
        AppText.SetLanguage("en");
        Check(AppText.Text("Discard unsaved signed document?") != AppText.Text("Signature integrity verification failed"), "Distinct keys must not collapse to one value.");
    }

    private static string[] Placeholders(string value) =>
        System.Text.RegularExpressions.Regex.Matches(value, @"(?<!\{)\{\d+(?:,[^}:]+)?(?::[^}]+)?\}(?!\})").Select(match => match.Value).OrderBy(value => value).ToArray();

    private static void CheckConsentLanguage()
    {
        using (var isolated = new ConsentBroker(new ServerOptions { ApplicationLanguage = "ru" }))
        {
            isolated.ApplyApplicationLanguage();
            Check(AppText.Language == "ru", "Consent must use explicit settings without consulting a global profile.");
        }
        string path = Path.Combine(Directory.GetCurrentDirectory(), "artifacts", "consent-language-" + Guid.NewGuid().ToString("N"), "profile.db");
        var database = new ProfileDatabase(path);
        database.SaveApplicationLanguage("ro");
        using var broker = new ConsentBroker(new ServerOptions { ApplicationLanguage = "en" }, database);
        broker.ApplyApplicationLanguage();
        Check(AppText.Language == "ro", "Consent must read the supplied settings database.");
        database.SaveApplicationLanguage("ru");
        broker.ApplyApplicationLanguage();
        Check(AppText.Language == "ru", "A running consent broker must refresh the saved language.");
    }

    private static void CheckServerOptions()
    {
        Check(new ServerOptions().ApplicationLanguage == "en", "A fresh settings object does not default to English.");
        Check(new ServerOptions().PreviewInformationLayout == "Top", "A fresh profile must default to the fading preview header.");
        try { new ServerOptions { PreviewInformationLayout = "Other" }.Validate(); throw new InvalidOperationException("An unsupported preview layout passed validation."); }
        catch (ArgumentException) { }
        foreach (string code in new[] { "en", "ro", "ru" })
        {
            var options = new ServerOptions { ApplicationLanguage = code };
            options.Validate();
            Check(options.ApplicationLanguage == code, "Validate rejected the supported language '" + code + "'.");
        }
        var rejected = new ServerOptions { ApplicationLanguage = "de" };
        try { rejected.Validate(); throw new InvalidOperationException("An unsupported application language passed validation."); }
        catch (ArgumentException) { }
    }

    private static void CheckProfilePersistence()
    {
        string directory = Path.Combine(Directory.GetCurrentDirectory(), "artifacts", "localization-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string path = Path.Combine(directory, "profile.db");
            var profile = new ProfileDatabase(path, "synthetic-localization-machine");
            Check(profile.LoadSettings().ApplicationLanguage == "en", "A fresh profile does not default to English.");
            var appDraft = profile.LoadSettings();
            appDraft.ApplicationTheme = "Dark";
            appDraft.PdfSignatureAppearance.CustomText = "Saved stamp";
            profile.SaveAppSettings(appDraft);
            var serverDraft = profile.LoadSettings();
            serverDraft.HttpPort = 19999;
            profile.SaveServerSettings(serverDraft);
            profile.SavePreviewInformationLayout("Side");
            profile.SaveApplicationLanguage("ru");
            var stored = profile.LoadSettings();
            Check(stored.ApplicationLanguage == "ru", "SaveApplicationLanguage did not persist the language.");
            Check(stored.HttpPort == 19999 && stored.ApplicationTheme == "Dark" && stored.PdfSignatureAppearance.CustomText == "Saved stamp",
                "Saving the language overwrote another page's drafts.");
            Check(stored.PreviewInformationLayout == "Side", "Saving the language lost the preview layout.");
            profile.SaveServerSettings(serverDraft);
            Check(profile.LoadSettings().PreviewInformationLayout == "Side" && profile.LoadSettings().ApplicationLanguage == "ru",
                "A stale server draft overwrote appearance preferences.");
            try { profile.SavePreviewInformationLayout("Other"); throw new InvalidOperationException("An unsupported preview layout was saved."); }
            catch (ArgumentException) { }
            profile.SaveApplicationTheme("Light");
            Check(profile.LoadSettings().ApplicationLanguage == "ru", "Saving the theme lost the saved language.");
            try { profile.SaveApplicationLanguage("fr"); throw new InvalidOperationException("An unsupported language was persisted."); }
            catch (ArgumentException) { }
            Check(profile.LoadSettings().ApplicationLanguage == "ru", "A rejected language changed the stored value.");
            string other = Path.Combine(directory, "machine-B.db");
            var transferred = new ProfileDatabase(other, "synthetic-localization-machine");
            transferred.SaveApplicationLanguage("ro");
            Check(new ProfileDatabase(other, "synthetic-localization-machine").LoadSettings().ApplicationLanguage == "ro",
                "The saved language did not survive reopening the database.");
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private static void CheckViewModelPreference()
    {
        string directory = Path.Combine(Directory.GetCurrentDirectory(), "artifacts", "localization-model-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string path = Path.Combine(directory, "profile.db");
            using (var model = new MainViewModel(path, new UnreachableHost()))
            {
                Check(model.LanguagePreference == "en" && AppText.Language == "en", "A fresh view model does not start in English.");
                model.LanguagePreference = "ro";
                model.PreviewInformationLayout = "Side";
                Check(AppText.Language == "ro", "LanguagePreference did not switch the active language.");
                Check(model.Status == "Server oprit", "LanguagePreference did not refresh the localized status text.");
                int notifications = 0;
                model.PropertyChanged += (_, args) => { if (args.PropertyName == nameof(MainViewModel.LanguagePreference)) notifications++; };
                model.LanguagePreference = "ro";
                Check(notifications == 0, "Repeated language assignment raised a spurious notification.");
                model.LanguagePreference = "ru";
                Check(notifications == 1 && model.Status == "Сервер остановлен", "The language change did not notify or refresh the status.");
                string stored = new ProfileDatabase(path, "unused").LoadSettings().ApplicationLanguage;
                Check(stored == "ru", "LanguagePreference did not persist the language first.");
                model.LanguagePreference = "fr";
                Check(model.LanguagePreference == "ru" && AppText.Language == "ru", "An unsupported language preference changed the active language.");
            }
            using (var reopened = new MainViewModel(path, new UnreachableHost()))
            {
                Check(reopened.LanguagePreference == "ru" && AppText.Language == "ru", "The saved language was not applied on startup.");
                Check(reopened.PreviewInformationLayout == "Side", "The selected preview layout was not restored on startup.");
                Check(reopened.ProviderStatus == "Обновите, чтобы обнаружить установленные сертификаты.", "The provider status is not localized at startup.");
                Check(reopened.Verification == "Откройте PDF, чтобы просмотреть его подписи.", "The verification placeholder is not localized at startup.");
            }
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private sealed class UnreachableHost : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
