using System.Text;
using AlertaDomesticoApi;
using FirebaseAdmin;
using FirebaseAdmin.Messaging;
using Google.Apis.Auth.OAuth2;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

var rawConn = Environment.GetEnvironmentVariable("DATABASE_URL")
              ?? builder.Configuration.GetConnectionString("DefaultConnection")
              ?? "Host=localhost;Database=alertadb;Username=postgres;Password=postgres";

var connString = ConvertDatabaseUrlIfNeeded(rawConn);
builder.Services.AddDbContext<AppDbContext>(options => options.UseNpgsql(connString));

var firebaseBase64 = Environment.GetEnvironmentVariable("FIREBASE_CREDENTIALS_BASE64");
var firebaseJson = Environment.GetEnvironmentVariable("FIREBASE_CREDENTIALS_JSON");
var googleCredPath = Environment.GetEnvironmentVariable("GOOGLE_APPLICATION_CREDENTIALS");

if (FirebaseApp.DefaultInstance == null)
{
    if (!string.IsNullOrWhiteSpace(googleCredPath) && File.Exists(googleCredPath))
    {
        FirebaseApp.Create(new AppOptions
        {
            Credential = GoogleCredential.GetApplicationDefault()
        });
    }
    else if (!string.IsNullOrWhiteSpace(firebaseBase64))
    {
        var decodedJson = Encoding.UTF8.GetString(Convert.FromBase64String(firebaseBase64.Trim()));
        var credential = CredentialFactory.FromJson<ServiceAccountCredential>(decodedJson).ToGoogleCredential();
        FirebaseApp.Create(new AppOptions
        {
            Credential = credential
        });
    }
    else if (!string.IsNullOrWhiteSpace(firebaseJson))
    {
        var credential = CredentialFactory.FromJson<ServiceAccountCredential>(firebaseJson).ToGoogleCredential();
        FirebaseApp.Create(new AppOptions
        {
            Credential = credential
        });
    }
}

var app = builder.Build();

using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    db.Database.EnsureCreated();
    db.Database.ExecuteSqlRaw("ALTER TABLE \"AlertEvents\" ADD COLUMN IF NOT EXISTS \"AcknowledgedBy\" text;");
    db.Database.ExecuteSqlRaw("ALTER TABLE \"Units\" ADD COLUMN IF NOT EXISTS \"InviteCode\" text NOT NULL DEFAULT '';");
}

app.MapGet("/", () => Results.Ok(new { status = "online", service = "Alerta Doméstico API" }));

app.MapPost("/api/setup-test", async (SetupRequest req, AppDbContext db) =>
{
    var macNormalized = req.MacAddress.Trim().ToUpperInvariant();
    var codeNormalized = (req.InviteCode ?? "CASA-1234").Trim().ToUpperInvariant();

    var unit = new Unit { Name = req.UnitName, InviteCode = codeNormalized };
    var device = new Device
    {
        UnitId = unit.Id,
        MacAddress = macNormalized,
        LocationName = req.DeviceLocation ?? "Botão Principal"
    };

    db.Units.Add(unit);
    db.Devices.Add(device);

    if (!string.IsNullOrWhiteSpace(req.FcmToken))
    {
        db.UnitMembers.Add(new UnitMember
        {
            UnitId = unit.Id,
            Name = req.MemberName ?? "Familiar",
            FcmToken = req.FcmToken.Trim()
        });
    }

    await db.SaveChangesAsync();
    return Results.Ok(new { message = "Unidade criada!", unitId = unit.Id, inviteCode = codeNormalized, mac = macNormalized });
});

app.MapPost("/api/units/join", async (JoinUnitRequest req, AppDbContext db) =>
{
    var code = req.InviteCode.Trim().ToUpperInvariant();
    var token = req.FcmToken.Trim();

    var unit = await db.Units
        .Include(u => u.Members)
        .FirstOrDefaultAsync(u => u.InviteCode == code && u.IsActive);

    if (unit == null)
        return Results.NotFound(new { error = "Código da casa não encontrado. Verifique com o administrador." });

    var existingMember = unit.Members.FirstOrDefault(m => m.FcmToken == token);
    if (existingMember != null)
    {
        existingMember.Name = req.MemberName.Trim();
    }
    else
    {
        db.UnitMembers.Add(new UnitMember
        {
            UnitId = unit.Id,
            Name = req.MemberName.Trim(),
            FcmToken = token
        });
    }

    await db.SaveChangesAsync();
    return Results.Ok(new { unitId = unit.Id, unitName = unit.Name, memberName = req.MemberName.Trim() });
});

app.MapPost("/api/alerts", async (AlertTriggerRequest req, AppDbContext db) =>
{
    var macNormalized = req.MacAddress.Trim().ToUpperInvariant();

    var device = await db.Devices
        .Include(d => d.Unit)
        .ThenInclude(u => u!.Members)
        .FirstOrDefaultAsync(d => d.MacAddress == macNormalized);

    if (device == null || device.Unit == null)
        return Results.NotFound(new { error = $"Dispositivo {macNormalized} não cadastrado." });

    device.LastSeenAt = DateTime.UtcNow;

    var alert = new AlertEvent
    {
        UnitId = device.UnitId,
        DeviceMac = device.MacAddress,
        DeviceLocation = device.LocationName
    };
    db.AlertEvents.Add(alert);
    await db.SaveChangesAsync();

    var tokens = device.Unit.Members
        .Select(m => m.FcmToken)
        .Where(t => !string.IsNullOrWhiteSpace(t))
        .Distinct()
        .ToList();

    int enviados = 0;
    var errosFirebase = new List<string>();

    if (FirebaseApp.DefaultInstance == null)
    {
        errosFirebase.Add("FirebaseApp não foi inicializado.");
    }
    else if (tokens.Count > 0)
    {
#pragma warning disable CS0618
        var multicast = new MulticastMessage
        {
            Tokens = tokens,
#pragma warning restore CS0618
            Data = new Dictionary<string, string>
            {
                { "type", "EMERGENCY" },
                { "title", $"🚨 EMERGÊNCIA - {device.Unit.Name}" },
                { "body", $"Botão acionado em: {device.LocationName}" },
                { "alertId", alert.Id.ToString() }
            },
            Android = new AndroidConfig
            {
                Priority = Priority.High
            }
        };

        var response = await FirebaseMessaging.DefaultInstance.SendEachForMulticastAsync(multicast);
        enviados = response.SuccessCount;
        foreach (var r in response.Responses.Where(r => !r.IsSuccess))
        {
            errosFirebase.Add(r.Exception?.Message ?? "Erro desconhecido no FCM");
        }
    }

    return Results.Ok(new
    {
        alertId = alert.Id,
        unit = device.Unit.Name,
        location = device.LocationName,
        notificacoesEnviadas = enviados,
        erros = errosFirebase
    });
});

app.MapPost("/api/alerts/{id:guid}/ack", async (Guid id, AckRequest? req, AppDbContext db) =>
{
    var alert = await db.AlertEvents.FindAsync(id);
    if (alert == null)
        return Results.NotFound(new { error = "Alerta não encontrado." });

    var unit = await db.Units
        .Include(u => u.Members)
        .FirstOrDefaultAsync(u => u.Id == alert.UnitId);

    string responderName = "Um familiar";
    var tokenSender = req?.FcmToken?.Trim();

    if (!string.IsNullOrWhiteSpace(tokenSender) && unit != null)
    {
        var member = unit.Members.FirstOrDefault(m => m.FcmToken == tokenSender);
        if (member != null && !string.IsNullOrWhiteSpace(member.Name))
        {
            responderName = member.Name;
        }
    }

    if (alert.Status != "ACKNOWLEDGED")
    {
        alert.Status = "ACKNOWLEDGED";
        alert.AcknowledgedAt = DateTime.UtcNow;
        alert.AcknowledgedBy = responderName;
        await db.SaveChangesAsync();

        if (unit != null && FirebaseApp.DefaultInstance != null)
        {
            var otherTokens = unit.Members
                .Where(m => !string.IsNullOrWhiteSpace(m.FcmToken) && m.FcmToken != tokenSender)
                .Select(m => m.FcmToken)
                .Distinct()
                .ToList();

            if (otherTokens.Count > 0)
            {
#pragma warning disable CS0618
                var infoMsg = new MulticastMessage
                {
                    Tokens = otherTokens,
#pragma warning restore CS0618
                    Data = new Dictionary<string, string>
                    {
                        { "type", "ACK_INFO" },
                        { "title", $"✅ Atendimento assumido - {unit.Name}" },
                        { "body", $"{responderName} confirmou que está atendendo ({alert.DeviceLocation})." },
                        { "alertId", alert.Id.ToString() },
                        { "acknowledgedBy", responderName }
                    },
                    Android = new AndroidConfig
                    {
                        Priority = Priority.High
                    }
                };

                await FirebaseMessaging.DefaultInstance.SendEachForMulticastAsync(infoMsg);
            }
        }
    }

    return Results.Ok(new
    {
        alertId = alert.Id,
        status = alert.Status,
        acknowledgedBy = alert.AcknowledgedBy,
        acknowledgedAt = alert.AcknowledgedAt
    });
});

app.MapGet("/api/alerts/{id:guid}/status", async (Guid id, AppDbContext db) =>
{
    var alert = await db.AlertEvents.FindAsync(id);
    if (alert == null)
        return Results.NotFound(new { error = "Alerta não encontrado." });

    return Results.Ok(new
    {
        alertId = alert.Id,
        status = alert.Status,
        acknowledgedBy = alert.AcknowledgedBy,
        acknowledgedAt = alert.AcknowledgedAt
    });
});

app.MapGet("/api/alerts", async (AppDbContext db) =>
{
    var list = await db.AlertEvents
        .OrderByDescending(a => a.TriggeredAt)
        .Take(20)
        .ToListAsync();
    return Results.Ok(list);
});

app.Run();

static string ConvertDatabaseUrlIfNeeded(string input)
{
    if (!input.StartsWith("postgres://") && !input.StartsWith("postgresql://"))
        return input;

    var uri = new Uri(input);
    var userInfo = uri.UserInfo.Split(':');
    var port = uri.Port > 0 ? uri.Port : 5432;

    return $"Host={uri.Host};Port={port};Database={uri.AbsolutePath.TrimStart('/')};Username={userInfo[0]};Password={userInfo[1]};SSL Mode=Require;Trust Server Certificate=true";
}
record SetupRequest(string UnitName, string MacAddress, string? DeviceLocation, string? MemberName, string? FcmToken, string? InviteCode);
record JoinUnitRequest(string InviteCode, string MemberName, string FcmToken);
record AlertTriggerRequest(string MacAddress);
record AckRequest(string? FcmToken);