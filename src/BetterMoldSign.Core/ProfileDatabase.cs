using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace BetterMoldSign.Core;

public sealed record CertificatePreference(string Sha256, bool Visible, bool Enabled)
{
    public bool UseForSigning => Visible && Enabled;
}

public sealed record SignatureAppearanceProfile(string Id, string Name, PdfSignatureAppearanceOptions Appearance, bool IsActive);

public sealed partial class ProfileDatabase
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };
    private readonly string path;
    private readonly string machine;
    public static string DefaultPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BetterMoldSign", "profile.db");

    public ProfileDatabase(string dbPath, string? machineIdentity = null)
    {
        if (!Path.IsPathFullyQualified(dbPath)) throw new ArgumentException("The database path must be absolute.");
        path = Path.GetFullPath(dbPath);
        machine = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(machineIdentity ?? LocalIdentity())));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "PRAGMA user_version";
        int version = Convert.ToInt32(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
        if (version > 3)
            throw new InvalidDataException("This profile was created by a newer BetterMoldSign version.");
        if (version == 3) return;
        if (version < 2)
        {
            command.CommandText = """
                CREATE TABLE IF NOT EXISTS settings (section TEXT PRIMARY KEY, value TEXT NOT NULL);
                CREATE TABLE IF NOT EXISTS machine_state (identity TEXT PRIMARY KEY, value TEXT NOT NULL);
                CREATE TABLE IF NOT EXISTS certificates (sha256 TEXT PRIMARY KEY, visible INTEGER NOT NULL, enabled INTEGER NOT NULL);
                CREATE TABLE IF NOT EXISTS assets (name TEXT PRIMARY KEY, extension TEXT NOT NULL, data BLOB NOT NULL);
                CREATE TABLE signature_profiles (
                    id TEXT PRIMARY KEY, name TEXT NOT NULL, appearance TEXT NOT NULL, extension TEXT, logo BLOB, is_active INTEGER NOT NULL
                );
                CREATE UNIQUE INDEX signature_profiles_active ON signature_profiles(is_active) WHERE is_active=1;
                """;
            command.ExecuteNonQuery();
            var legacy = Read<ServerOptions>(connection, "settings", "section", "profile", transaction);
            if (legacy is not null)
            {
                AddNewPortalOrigins(legacy);
                Upsert(connection, transaction, "settings", "section", "profile", SerializeSharedSettings(legacy));
            }
            command.CommandText = """
                INSERT INTO signature_profiles (id,name,appearance,extension,logo,is_active)
                SELECT 'default','Default',$appearance,
                    (SELECT extension FROM assets WHERE name='signature-logo'),
                    (SELECT data FROM assets WHERE name='signature-logo'),1;
                DELETE FROM assets WHERE name='signature-logo';
                PRAGMA user_version=2;
                """;
            command.Parameters.AddWithValue("$appearance", SerializeAppearance(legacy?.PdfSignatureAppearance ?? new()));
            command.ExecuteNonQuery();
        }
        command.Parameters.Clear();
        command.CommandText = """
            CREATE TABLE usage_history (
                id INTEGER PRIMARY KEY, occurred_utc INTEGER NOT NULL,
                kind INTEGER NOT NULL CHECK(kind BETWEEN 0 AND 2),
                scope TEXT NOT NULL, certificate_sha256 TEXT NOT NULL, certificate_name TEXT NOT NULL,
                issuer_name TEXT NOT NULL, provider_name TEXT NOT NULL, profile_name TEXT,
                result INTEGER NOT NULL CHECK(result BETWEEN 0 AND 3)
            );
            CREATE INDEX usage_history_time ON usage_history(occurred_utc DESC,id DESC);
            PRAGMA user_version=3;
            """;
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    public ServerOptions LoadSettings()
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        var options = ReadSettings(connection, transaction);
        var preferences = ReadCertificatePreferences(connection, transaction);
        options.HiddenCertificateSha256 = preferences.Where(value => !value.Visible).Select(value => value.Sha256).ToArray();
        options.DisabledCertificateSha256 = preferences.Where(value => !value.Enabled).Select(value => value.Sha256).ToArray();
        options.PdfSignatureAppearance = ReadSignatureProfiles(connection, transaction, activeOnly: true).Single().Appearance;
        return options;
    }

    private ServerOptions ReadSettings(SqliteConnection connection, SqliteTransaction transaction)
    {
        var options = Read<ServerOptions>(connection, "settings", "section", "profile", transaction) ?? new ServerOptions();
        var local = Read<LocalState>(connection, "machine_state", "identity", machine, transaction);
        options.NativeApiKey = local?.NativeApiKey;
        options.TlsCertificatePath = local?.TlsCertificatePath;
        options.TlsCertificatePassword = local?.TlsCertificatePassword;
        options.ManagedTlsCertificateSha256 = local?.ManagedTlsCertificateSha256;
        return options;
    }

    public void EnsureBuiltInSignatureProfiles(bool makeDefault = false)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "SELECT COUNT(*) FROM settings WHERE section='builtin-moldsign-style-v1'";
        if (Convert.ToInt64(command.ExecuteScalar()) != 0)
        {
            UpdateBuiltInDimensions(connection, transaction);
            transaction.Commit();
            return;
        }
        command.CommandText = "SELECT COUNT(*) FROM signature_profiles WHERE id=$id OR name='MoldSign style' COLLATE NOCASE";
        command.Parameters.AddWithValue("$id", SignatureAppearancePresets.MoldSignStyleId);
        if (Convert.ToInt64(command.ExecuteScalar()) == 0)
        {
            command.CommandText = "INSERT INTO signature_profiles(id,name,appearance,extension,logo,is_active) VALUES($id,'MoldSign style',$appearance,'.png',$logo,0)";
            command.Parameters.AddWithValue("$appearance", SerializeAppearance(SignatureAppearancePresets.MoldSignStyle()));
            command.Parameters.AddWithValue("$logo", SignatureAppearancePresets.ReadCrest()); command.ExecuteNonQuery();
            if (makeDefault) ActivateSignatureProfile(connection, transaction, SignatureAppearancePresets.MoldSignStyleId);
        }
        command.CommandText = "INSERT INTO settings(section,value) VALUES('builtin-moldsign-style-v1','1')";
        command.ExecuteNonQuery();
        UpdateBuiltInDimensions(connection, transaction);
        transaction.Commit();
    }

    private static void UpdateBuiltInDimensions(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "SELECT COUNT(*) FROM settings WHERE section='builtin-moldsign-style-v2'";
        if (Convert.ToInt64(command.ExecuteScalar()) != 0) return;
        command.CommandText = "SELECT appearance FROM signature_profiles WHERE id=$id";
        command.Parameters.AddWithValue("$id", SignatureAppearancePresets.MoldSignStyleId);
        if (command.ExecuteScalar() is string json)
        {
            var appearance = JsonSerializer.Deserialize<PdfSignatureAppearanceOptions>(json, Json)!;
            // Upgrade the old factory dimensions once, preserving user-edited sizes and all other fields/artwork.
            if (appearance.WidthMillimetres is null && appearance.Width == 0.70 && appearance.Height == 0.16
                && appearance.FontSize == 10 && appearance.LogoPosition == "Right")
            {
                appearance.Width = 0.28; appearance.Height = 0.07;
                appearance.WidthMillimetres = 58.8; appearance.HeightMillimetres = 20.79;
                command.CommandText = "UPDATE signature_profiles SET appearance=$appearance WHERE id=$id";
                command.Parameters.AddWithValue("$appearance", SerializeAppearance(appearance)); command.ExecuteNonQuery();
            }
        }
        command.CommandText = "INSERT INTO settings(section,value) VALUES('builtin-moldsign-style-v2','1')";
        command.ExecuteNonQuery();
    }

    public IReadOnlyList<SignatureAppearanceProfile> GetSignatureProfiles()
    {
        using var connection = Open();
        return ReadSignatureProfiles(connection);
    }

    private IReadOnlyList<SignatureAppearanceProfile> ReadSignatureProfiles(SqliteConnection connection, SqliteTransaction? transaction = null, bool activeOnly = false)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = activeOnly
            ? "SELECT id,name,appearance,extension,logo,is_active FROM signature_profiles WHERE is_active=1"
            : "SELECT id,name,appearance,extension,logo,is_active FROM signature_profiles ORDER BY name COLLATE NOCASE,id";
        using var reader = command.ExecuteReader();
        var profiles = new List<SignatureAppearanceProfile>();
        while (reader.Read())
        {
            var appearance = JsonSerializer.Deserialize<PdfSignatureAppearanceOptions>(reader.GetString(2), Json)
                ?? throw new InvalidDataException("Signature appearance settings are missing.");
            appearance.LogoImagePath = reader.IsDBNull(4) ? null : MaterializeLogo(reader.GetString(3), (byte[])reader[4]);
            profiles.Add(new(reader.GetString(0), reader.GetString(1), appearance, reader.GetBoolean(5)));
        }
        return profiles;
    }

    private string MaterializeLogo(string extension, byte[] data)
    {
        if (data.Length is <= 0 or > 2_000_000 || extension is not (".png" or ".jpg" or ".jpeg"))
            throw new InvalidDataException("Invalid embedded signature image.");
        string directory = Path.Combine(Path.GetDirectoryName(path)!, "cache");
        Directory.CreateDirectory(directory);
        byte[] hash = SHA256.HashData(data);
        string assetPath = Path.Combine(directory, Convert.ToHexString(hash) + extension);
        if (!File.Exists(assetPath) || new FileInfo(assetPath).Length != data.Length || !SHA256.HashData(File.ReadAllBytes(assetPath)).AsSpan().SequenceEqual(hash))
            File.WriteAllBytes(assetPath, data);
        return assetPath;
    }

    public string SaveSignatureProfile(string? id, string name, PdfSignatureAppearanceOptions appearance, bool makeActive = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        name = name.Trim();
        if (name.Length > 80 || name.Any(char.IsControl))
            throw new ArgumentException("Signature profile names must be no more than 80 characters and contain no control characters.", nameof(name));
        ArgumentNullException.ThrowIfNull(appearance);
        appearance.Validate();
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using (var names = connection.CreateCommand())
        {
            names.Transaction = transaction;
            names.CommandText = "SELECT id,name FROM signature_profiles";
            using var reader = names.ExecuteReader();
            while (reader.Read())
                if (reader.GetString(0) != id && string.Equals(reader.GetString(1), name, StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("A signature profile already has that name.", nameof(name));
        }
        bool create = id is null;
        id ??= Guid.NewGuid().ToString("N");
        WriteAppearance(connection, transaction, id, name, appearance, create);
        if (makeActive) ActivateSignatureProfile(connection, transaction, id);
        transaction.Commit();
        return id;
    }

    public void SetActiveSignatureProfile(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        ActivateSignatureProfile(connection, transaction, id);
        transaction.Commit();
    }

    private static void ActivateSignatureProfile(SqliteConnection connection, SqliteTransaction transaction, string id)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "UPDATE signature_profiles SET is_active=0 WHERE is_active=1";
        command.ExecuteNonQuery();
        command.CommandText = "UPDATE signature_profiles SET is_active=1 WHERE id=$id";
        command.Parameters.AddWithValue("$id", id);
        if (command.ExecuteNonQuery() == 0) throw new ArgumentException("The signature profile no longer exists.");
    }

    public void DeleteSignatureProfile(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM signature_profiles WHERE id=$id AND (SELECT COUNT(*) FROM signature_profiles)>1";
        command.Parameters.AddWithValue("$id", id);
        if (command.ExecuteNonQuery() == 0)
            throw new InvalidOperationException("The signature profile is missing or is the only remaining profile.");
        command.CommandText = """
            UPDATE signature_profiles SET is_active=1
            WHERE id=(SELECT id FROM signature_profiles ORDER BY name COLLATE NOCASE,id LIMIT 1)
                AND NOT EXISTS (SELECT 1 FROM signature_profiles WHERE is_active=1)
            """;
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    public void SaveServerSettings(ServerOptions value) => SaveSection(value, app: false);
    public void SaveAppSettings(ServerOptions value) => SaveSection(value, app: true);

    public TrayColors LoadTrayColors()
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        var defaults = new TrayColors();
        JsonElement colors;
        try { colors = Read<JsonElement>(connection, "settings", "section", "tray-colors", transaction); }
        catch (JsonException) { return defaults; }
        if (colors.ValueKind != JsonValueKind.Object) return defaults;
        return new TrayColors(
            ReadColor(nameof(TrayColors.Stopped), defaults.Stopped),
            ReadColor(nameof(TrayColors.Running), defaults.Running),
            ReadColor(nameof(TrayColors.Token), defaults.Token));

        string ReadColor(string name, string fallback)
        {
            if (!colors.TryGetProperty(name, out var color) || color.ValueKind != JsonValueKind.String) return fallback;
            try { return TrayColors.Normalize(color.GetString()) ?? fallback; }
            catch (InvalidOperationException) { return fallback; }
        }
    }

    public TrayColors SaveTrayColors(TrayColors value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var colors = new TrayColors(RequireColor(value.Stopped), RequireColor(value.Running), RequireColor(value.Token));
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        Upsert(connection, transaction, "settings", "section", "tray-colors", JsonSerializer.Serialize(colors, Json));
        transaction.Commit();
        return colors;

        static string RequireColor(string color) => TrayColors.Normalize(color)
            ?? throw new ArgumentException("Tray colors must use #RRGGBB notation.", nameof(value));
    }

    public void SaveApplicationTheme(string theme)
    {
        if (theme is not ("System" or "Light" or "Dark")) throw new ArgumentException("Choose System, Light, or Dark.", nameof(theme));
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        var stored = ReadSettings(connection, transaction);
        stored.ApplicationTheme = theme;
        WriteSettings(connection, transaction, stored);
        transaction.Commit();
    }
    public void SaveApplicationLanguage(string language)
    {
        if (language is not ("en" or "ro" or "ru")) throw new ArgumentException("Choose English, Romanian or Russian.", nameof(language));
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        var stored = ReadSettings(connection, transaction);
        stored.ApplicationLanguage = language;
        WriteSettings(connection, transaction, stored);
        transaction.Commit();
    }
    public void SavePreviewInformationLayout(string layout)
    {
        if (layout is not ("Top" or "Side")) throw new ArgumentException("Choose Top or Side.", nameof(layout));
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        var stored = ReadSettings(connection, transaction);
        stored.PreviewInformationLayout = layout;
        WriteSettings(connection, transaction, stored);
        transaction.Commit();
    }
    public void SaveSettings(ServerOptions value)
    {
        value.Validate();
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        WriteSettings(connection, transaction, value);
        WriteAppearance(connection, transaction, null, null, value.PdfSignatureAppearance);
        transaction.Commit();
    }

    private void SaveSection(ServerOptions value, bool app)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        var stored = ReadSettings(connection, transaction);
        if (app)
        {
            stored.ApplicationTheme = value.ApplicationTheme;
            stored.PdfSignatureAppearance = value.PdfSignatureAppearance.Copy();
        }
        else
        {
            stored.HttpPort = value.HttpPort;
            stored.HttpsPort = value.HttpsPort;
            stored.TlsCertificatePath = value.TlsCertificatePath;
            stored.TlsCertificatePassword = value.TlsCertificatePassword;
            stored.ManagedTlsCertificateSha256 = value.ManagedTlsCertificateSha256;
            stored.NativeApiKey = value.NativeApiKey;
            stored.AllowedOrigins = value.AllowedOrigins;
            stored.Pkcs11Modules = value.Pkcs11Modules;
            stored.AllowLegacySha1 = value.AllowLegacySha1;
            stored.StartServerOnAppLaunch = value.StartServerOnAppLaunch;
            stored.TimestampUrl = value.TimestampUrl;
        }
        stored.Validate();
        WriteSettings(connection, transaction, stored);
        if (app) WriteAppearance(connection, transaction, null, null, stored.PdfSignatureAppearance);
        transaction.Commit();
    }

    private static string SerializeSharedSettings(ServerOptions value)
    {
        var transferable = JsonSerializer.Deserialize<ServerOptions>(JsonSerializer.Serialize(value, Json), Json)!;
        transferable.NativeApiKey = null;
        transferable.TlsCertificatePath = null;
        transferable.TlsCertificatePassword = null;
        transferable.ManagedTlsCertificateSha256 = null;
        transferable.PdfSignatureAppearance = new();
        return JsonSerializer.Serialize(transferable, Json);
    }

    private void WriteSettings(SqliteConnection connection, SqliteTransaction transaction, ServerOptions value)
    {
        Upsert(connection, transaction, "settings", "section", "profile", SerializeSharedSettings(value));
        Upsert(connection, transaction, "machine_state", "identity", machine, JsonSerializer.Serialize(new LocalState(
            value.NativeApiKey, value.TlsCertificatePath, value.TlsCertificatePassword, value.ManagedTlsCertificateSha256), Json));
    }

    private static string SerializeAppearance(PdfSignatureAppearanceOptions appearance)
    {
        var portable = appearance.Copy();
        portable.LogoImagePath = null;
        return JsonSerializer.Serialize(portable, Json);
    }

    private static void WriteAppearance(SqliteConnection connection, SqliteTransaction transaction, string? id, string? name,
        PdfSignatureAppearanceOptions appearance, bool create = false)
    {
        byte[]? logo = null;
        string? extension = null;
        if (!string.IsNullOrWhiteSpace(appearance.LogoImagePath))
        {
            extension = Path.GetExtension(appearance.LogoImagePath).ToLowerInvariant();
            if (!Path.IsPathFullyQualified(appearance.LogoImagePath) || new FileInfo(appearance.LogoImagePath).Length is <= 0 or > 2_000_000)
                throw new ArgumentException("Choose a PNG/JPEG no larger than 2 MB.");
            logo = File.ReadAllBytes(appearance.LogoImagePath);
            if (logo.Length is <= 0 or > 2_000_000 || extension is not (".png" or ".jpg" or ".jpeg")) throw new ArgumentException("Choose a PNG/JPEG no larger than 2 MB.");
        }
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = create
            ? "INSERT INTO signature_profiles (id,name,appearance,extension,logo,is_active) VALUES($id,$name,$appearance,$extension,$logo,0)"
            : """
              UPDATE signature_profiles SET name=COALESCE($name,name),appearance=$appearance,extension=$extension,logo=$logo
              WHERE ($id IS NULL AND is_active=1) OR id=$id
              """;
        command.Parameters.AddWithValue("$id", (object?)id ?? DBNull.Value);
        command.Parameters.AddWithValue("$name", (object?)name ?? DBNull.Value);
        command.Parameters.AddWithValue("$appearance", SerializeAppearance(appearance));
        command.Parameters.AddWithValue("$extension", (object?)extension ?? DBNull.Value);
        command.Parameters.AddWithValue("$logo", (object?)logo ?? DBNull.Value);
        if (command.ExecuteNonQuery() == 0) throw new ArgumentException("The signature profile no longer exists.");
    }

    public IReadOnlyList<CertificatePreference> GetCertificatePreferences()
    {
        using var connection = Open();
        return ReadCertificatePreferences(connection);
    }

    private static IReadOnlyList<CertificatePreference> ReadCertificatePreferences(SqliteConnection connection, SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT sha256,visible,enabled FROM certificates ORDER BY sha256";
        using var reader = command.ExecuteReader();
        var result = new List<CertificatePreference>();
        while (reader.Read()) result.Add(new CertificatePreference(reader.GetString(0), reader.GetBoolean(1), reader.GetBoolean(2)));
        return result;
    }

    public void SetCertificatePreference(string sha256, bool visible, bool enabled) =>
        SetCertificatePreferences([new(sha256, visible, enabled)]);

    public void RemoveCertificatePreference(string sha256) => RemoveCertificatePreferenceAfter(sha256, static () => { });

    public void RemoveCertificatePreferenceAfter(string sha256, Action confirmedRemoval)
    {
        ArgumentNullException.ThrowIfNull(confirmedRemoval);
        if (sha256 is not { Length: 64 } || sha256.Any(character => !Uri.IsHexDigit(character)))
            throw new ArgumentException("A certificate SHA-256 is required.");
        using var connection = Open(); using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "DELETE FROM certificates WHERE sha256=$sha";
        command.Parameters.AddWithValue("$sha", sha256.ToUpperInvariant()); command.ExecuteNonQuery();
        // Acquire the write lock first; cancellation/failure rolls back the uncommitted preference removal.
        confirmedRemoval();
        transaction.Commit();
    }

    public void SetCertificatePreferences(IEnumerable<CertificatePreference> preferences)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        var values = preferences.ToArray();
        if (values.Any(value => value is null || value.Sha256 is not { Length: 64 } || value.Sha256.Any(character => !Uri.IsHexDigit(character))))
            throw new ArgumentException("A certificate SHA-256 is required.");
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO certificates VALUES($sha,$visible,$enabled) ON CONFLICT(sha256) DO UPDATE SET visible=excluded.visible,enabled=excluded.enabled";
        var hash = command.Parameters.Add("$sha", SqliteType.Text);
        var visible = command.Parameters.Add("$visible", SqliteType.Integer);
        var enabled = command.Parameters.Add("$enabled", SqliteType.Integer);
        foreach (var value in values)
        {
            hash.Value = value.Sha256.ToUpperInvariant();
            visible.Value = value.UseForSigning;
            enabled.Value = value.UseForSigning;
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    public void ImportLegacySettings(string jsonPath)
    {
        if (!File.Exists(jsonPath)) return;
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        if (Read<ServerOptions>(connection, "settings", "section", "profile", transaction) is not null) return;
        using var json = JsonDocument.Parse(File.ReadAllText(jsonPath));
        if (!json.RootElement.TryGetProperty("Signing", out var section)) return;
        var value = section.Deserialize<ServerOptions>(Json) ?? new ServerOptions();
        // The native application starts with Windows providers instead of inherited MoldSign DLL paths.
        value.Pkcs11Modules = [];
        AddNewPortalOrigins(value);
        WriteSettings(connection, transaction, value);
        WriteAppearance(connection, transaction, null, null, value.PdfSignatureAppearance);
        transaction.Commit();
    }

    private static void AddNewPortalOrigins(ServerOptions value) =>
        value.AllowedOrigins = (value.AllowedOrigins ?? []).Union(ServerOptions.LegacyPortalOrigins.Skip(4), StringComparer.Ordinal).ToArray();

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false, DefaultTimeout = 5 }.ToString());
        connection.Open();
        return connection;
    }

    private static T? Read<T>(SqliteConnection connection, string table, string key, string id, SqliteTransaction transaction)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"SELECT value FROM {table} WHERE {key}=$id";
        command.Parameters.AddWithValue("$id", id);
        return command.ExecuteScalar() is string value ? JsonSerializer.Deserialize<T>(value, Json) : default;
    }

    private static void Upsert(SqliteConnection connection, SqliteTransaction transaction, string table, string key, string id, string value)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"INSERT INTO {table}({key},value) VALUES($id,$value) ON CONFLICT({key}) DO UPDATE SET value=excluded.value";
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$value", value);
        command.ExecuteNonQuery();
    }

    private sealed record LocalState(string? NativeApiKey, string? TlsCertificatePath, string? TlsCertificatePassword, string? ManagedTlsCertificateSha256);

    private static string LocalIdentity()
    {
        if (!OperatingSystem.IsWindows()) return $"{Environment.MachineName}/{Environment.UserName}";
        using var registry = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryView.Registry64);
        using var cryptography = registry.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
        string installation = cryptography?.GetValue("MachineGuid") as string ?? throw new InvalidOperationException("The Windows installation identity is unavailable.");
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        return installation + "/" + (identity.User?.Value ?? throw new InvalidOperationException("The Windows account identity is unavailable."));
    }
}
