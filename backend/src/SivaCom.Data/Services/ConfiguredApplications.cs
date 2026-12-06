using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using SivaCom.Data.Security;

namespace SivaCom.Data.Services;

/// <summary>
/// One consuming application as written in the <c>Applications</c> section
/// of SivaCom's configuration file:
///
/// <code>
/// "Applications": [
///   {
///     "Code": "hms-web",
///     "Name": "Sivayaan HMS",
///     "Enabled": true,
///     "Keys": [ { "KeyId": "hms-2026-10", "Secret": "..." } ],
///     "Templates": {
///       "PasswordResetOtp": { "Name": "sivayaan_otp", "Language": "en" },
///       "Welcome":             { "Name": "hms_welcome", "Language": "en", "Parameters": 2 },
///       "Reminder":            { "Name": "hms_followup_reminder", "Language": "en",
///                                "ParameterNames": [ "patient_name", "hospital_name", "followup_date", "phone_number" ] },
///       "AppointmentReminder": { "Name": "hms_appointment_reminder", "Language": "en",
///                                "ParameterNames": [ "patient_name", "hospital_name", "doctor_name", "appointment_date", "appointment_time", "phone_number" ] },
///       "Common":              { "Name": "common", "Language": "en", "Parameters": 2 },
///       "Bill":                { "Name": "hms_bill_generated", "Language": "en",
///                                "ParameterNames": [ "patient_name", "bill_number", "bill_date", "hospital_name", "amount", "phone_number" ] },
///       "Prescription":        { "Name": "hms_prescription_ready", "Language": "en",
///                                "ParameterNames": [ "patient_name", "hospital_name", "visit_date", "doctor_name", "phone_number" ] }
///     }
///   }
/// ]
/// </code>
///
/// The same KeyId and Secret go into the application's own config file
/// (HMS_WEB: the SivaCom section), so a deployment is two files and no
/// clicking.
/// </summary>
public sealed class ConfiguredApplication
{
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public List<ConfiguredKey> Keys { get; set; } = [];
    public ConfiguredTemplates Templates { get; set; } = new();
}

public sealed class ConfiguredKey
{
    public string KeyId { get; set; } = "";

    /// <summary>At least 32 characters of randomness. The application signs
    /// with exactly this value.</summary>
    public string Secret { get; set; } = "";

    /// <summary>True stops the key working without deleting it from the file,
    /// which is the second half of a rotation.</summary>
    public bool Revoked { get; set; }
}

public sealed class ConfiguredTemplates
{
    public ConfiguredTemplate? PasswordResetOtp { get; set; }
    public ConfiguredTemplate? Welcome { get; set; }
    public ConfiguredTemplate? Reminder { get; set; }

    /// <summary>Appointment reminders: batched like <see cref="Reminder"/>, on their own template.</summary>
    public ConfiguredTemplate? AppointmentReminder { get; set; }

    /// <summary>A general name-and-message template.</summary>
    public ConfiguredTemplate? Common { get; set; }

    /// <summary>Bill and prescription templates have a <b>Document</b> header: the PDF goes there.</summary>
    public ConfiguredTemplate? Bill { get; set; }
    public ConfiguredTemplate? Prescription { get; set; }

    /// <summary>Every template but the OTP one, which has its own rules.</summary>
    public IEnumerable<(MessagePurpose Purpose, ConfiguredTemplate? Template)> Messages() =>
    [
        (MessagePurpose.Welcome, Welcome), (MessagePurpose.Reminder, Reminder), (MessagePurpose.AppointmentReminder, AppointmentReminder),
        (MessagePurpose.Common, Common), (MessagePurpose.Bill, Bill), (MessagePurpose.Prescription, Prescription),
    ];
}

public sealed class ConfiguredTemplate
{
    /// <summary>The template name exactly as approved in WhatsApp Manager.</summary>
    public string Name { get; set; } = "";

    /// <summary>Exactly as approved: "en" and "en_US" are different templates to Meta.</summary>
    public string Language { get; set; } = "en";

    /// <summary>Body placeholders. Ignored for PasswordResetOtp, which always has one (the code).</summary>
    public int Parameters { get; set; }

    /// <summary>
    /// For a template approved with named parameters (<c>{{name}}</c>), the
    /// names in the order the application sends the values. Parameters may
    /// then be left out; if given it must equal the number of names.
    /// </summary>
    public List<string>? ParameterNames { get; set; }

    public int Count => ParameterNames is { Count: > 0 } n ? n.Count : Parameters;
}

/// <summary>
/// Makes the database match the <c>Applications</c> section at startup.
///
/// The file is the source of truth for every application it lists: name,
/// enabled, templates, and each listed key (added, its secret updated, or
/// revoked as the file says). Keys issued from the dashboard are left
/// alone, so the dashboard still works for an application the file does not
/// list — but anything the file does say wins at the next restart.
/// </summary>
public sealed class ConfiguredApplicationsSync(IDbContextFactory<CommDbContext> factory, Crypto crypto, TimeProvider time)
{
    private static readonly Regex CodePattern = new("^[a-z0-9][a-z0-9-]{1,39}$", RegexOptions.Compiled);
    private static readonly Regex KeyIdPattern = new("^[A-Za-z0-9._-]{1,40}$", RegexOptions.Compiled);
    public static readonly Regex ParameterNamePattern = new("^[a-z][a-z0-9_]{0,39}$", RegexOptions.Compiled);

    /// <summary>
    /// Every mistake in the section, worded for the person editing the file.
    /// Checked before anything is written, so a half-valid file changes nothing.
    /// </summary>
    public static List<string> Validate(IReadOnlyList<ConfiguredApplication> apps)
    {
        var errors = new List<string>();
        var codes = new HashSet<string>();

        for (var i = 0; i < apps.Count; i++)
        {
            var a = apps[i];
            var where = $"Applications[{i}] ({a.Code})";

            if (!CodePattern.IsMatch(a.Code ?? "")) errors.Add($"{where}: Code must be 2–40 lower-case letters, digits or hyphens.");
            else if (!codes.Add(a.Code!)) errors.Add($"{where}: Code is listed twice.");
            if (string.IsNullOrWhiteSpace(a.Name)) errors.Add($"{where}: Name is required.");

            var keyIds = new HashSet<string>();
            foreach (var k in a.Keys)
            {
                if (!KeyIdPattern.IsMatch(k.KeyId ?? "")) errors.Add($"{where}: KeyId '{k.KeyId}' must be 1–40 of A-Z a-z 0-9 . _ -.");
                else if (!keyIds.Add(k.KeyId!)) errors.Add($"{where}: KeyId '{k.KeyId}' is listed twice.");
                if ((k.Secret ?? "").Length < 32) errors.Add($"{where}: the Secret for key '{k.KeyId}' must be at least 32 characters.");
            }

            if (a.Enabled && !a.Keys.Any(k => !k.Revoked))
                errors.Add($"{where}: an enabled application needs at least one key that is not revoked.");

            Check(a.Templates.PasswordResetOtp, $"{where} Templates.PasswordResetOtp", 1, 1);
            Check(a.Templates.Welcome, $"{where} Templates.Welcome", 0, 10);
            Check(a.Templates.Reminder, $"{where} Templates.Reminder", 1, 10);
            Check(a.Templates.AppointmentReminder, $"{where} Templates.AppointmentReminder", 1, 10);
            Check(a.Templates.Common, $"{where} Templates.Common", 1, 10);
            Check(a.Templates.Bill, $"{where} Templates.Bill", 0, 10);
            Check(a.Templates.Prescription, $"{where} Templates.Prescription", 0, 10);
        }

        return errors;

        void Check(ConfiguredTemplate? t, string where, int min, int max)
        {
            if (t is null) return;
            if (string.IsNullOrWhiteSpace(t.Name)) errors.Add($"{where}: Name is required.");
            if (string.IsNullOrWhiteSpace(t.Language)) errors.Add($"{where}: Language is required.");
            if (min != max && t.Count is var p && (p < min || p > max)) errors.Add($"{where}: Parameters must be {min}–{max}.");

            if (t.ParameterNames is { Count: > 0 } names)
            {
                if (min == max) errors.Add($"{where}: ParameterNames is not used for this template.");
                if (t.Parameters != 0 && t.Parameters != names.Count)
                    errors.Add($"{where}: Parameters is {t.Parameters} but {names.Count} ParameterNames are listed.");
                foreach (var n in names.Where(n => !ParameterNamePattern.IsMatch(n ?? "")))
                    errors.Add($"{where}: parameter name '{n}' must be lower-case letters, digits or _, as in the approved template.");
                if (names.Distinct().Count() != names.Count) errors.Add($"{where}: a parameter name is listed twice.");
            }
        }
    }

    /// <returns>A one-line summary per application, for the startup log.</returns>
    public async Task<List<string>> ApplyAsync(IReadOnlyList<ConfiguredApplication> apps, CancellationToken ct)
    {
        var errors = Validate(apps);
        if (errors.Count > 0)
            throw new InvalidOperationException("The Applications section is not valid:\n  " + string.Join("\n  ", errors));

        var now = time.GetUtcNow().UtcDateTime;
        var summary = new List<string>();

        await using var db = await factory.CreateDbContextAsync(ct);

        foreach (var c in apps)
        {
            var app = await db.Applications.Include(a => a.Keys).Include(a => a.Templates)
                .FirstOrDefaultAsync(a => a.Code == c.Code, ct);

            if (app is null)
            {
                app = new Application { Id = Guid.CreateVersion7(), Code = c.Code, CreatedAt = now };
                db.Applications.Add(app);
                db.AuditEvents.Add(new AuditEvent { ApplicationId = app.Id, EventType = AuditTypes.ApplicationRegistered, Detail = "from configuration", CreatedAt = now });
            }

            app.Name = c.Name.Trim();
            app.IsActive = c.Enabled;

            foreach (var k in c.Keys)
            {
                var key = app.Keys.FirstOrDefault(x => x.KeyId == k.KeyId);
                if (key is null)
                {
                    key = new ApplicationKey { Id = Guid.CreateVersion7(), ApplicationId = app.Id, KeyId = k.KeyId, SecretEncrypted = crypto.Encrypt(k.Secret), CreatedAt = now };
                    db.ApplicationKeys.Add(key);
                    db.AuditEvents.Add(new AuditEvent { ApplicationId = app.Id, EventType = AuditTypes.KeyIssued, Detail = $"{k.KeyId} from configuration", CreatedAt = now });
                }
                else if (!SameSecret(key, k.Secret))
                {
                    key.SecretEncrypted = crypto.Encrypt(k.Secret);
                    db.AuditEvents.Add(new AuditEvent { ApplicationId = app.Id, EventType = AuditTypes.KeyIssued, Detail = $"{k.KeyId} secret changed in configuration", CreatedAt = now });
                }

                if (k.Revoked && key.RevokedAt is null)
                {
                    key.RevokedAt = now;
                    db.AuditEvents.Add(new AuditEvent { ApplicationId = app.Id, EventType = AuditTypes.KeyRevoked, Detail = $"{k.KeyId} from configuration", CreatedAt = now });
                }
                else if (!k.Revoked)
                {
                    key.RevokedAt = null;
                }
            }

            SetTemplate(db, app, MessagePurpose.PasswordResetOtp, c.Templates.PasswordResetOtp, fixedParameters: 1);
            foreach (var (purpose, template) in c.Templates.Messages())
                SetTemplate(db, app, purpose, template, fixedParameters: null);

            summary.Add($"{c.Code}: {(c.Enabled ? "enabled" : "disabled")}, {c.Keys.Count(k => !k.Revoked)} live key(s), " +
                        $"OTP template {c.Templates.PasswordResetOtp?.Name ?? "(none)"}, " +
                        string.Join(", ", c.Templates.Messages().Select(m => $"{m.Purpose.ToString().ToLowerInvariant()} template {m.Template?.Name ?? "(none)"}")));
        }

        await db.SaveChangesAsync(ct);
        return summary;
    }

    private bool SameSecret(ApplicationKey key, string secret)
    {
        try { return CryptographicOperations.FixedTimeEquals(System.Text.Encoding.UTF8.GetBytes(crypto.Decrypt(key.SecretEncrypted)), System.Text.Encoding.UTF8.GetBytes(secret)); }
        catch (CryptographicException) { return false; } // master key changed: the file's value replaces it
    }

    private static void SetTemplate(CommDbContext db, Application app, MessagePurpose purpose, ConfiguredTemplate? t, int? fixedParameters)
    {
        if (t is null) return;

        var row = app.Templates.FirstOrDefault(x => x.Purpose == purpose);
        if (row is null)
        {
            row = new ApplicationTemplate { Id = Guid.CreateVersion7(), ApplicationId = app.Id, Purpose = purpose };
            db.ApplicationTemplates.Add(row);
        }

        row.TemplateName = t.Name.Trim();
        row.LanguageCode = t.Language.Trim();
        row.ParameterCount = fixedParameters ?? t.Count;
        row.ParameterNames = fixedParameters is null && t.ParameterNames is { Count: > 0 } names ? string.Join(',', names) : null;
    }
}
