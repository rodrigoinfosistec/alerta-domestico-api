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
}

app.MapGet("/", () => Results.Ok(new { status = "online", service = "Alerta Doméstico API" }));

app.MapPost("/api/setup-test", async (SetupRequest req, AppDbContext db) =>
{
    var macNormalized = req.MacAddress.Trim().ToUpperInvariant();

    var unit = new Unit { Name = req.UnitName };
    var device = new Device
    {
        UnitId = unit.Id,
        MacAddress = macNormalized,
        LocationName = req.DeviceLocation ?? "Botão Principal"
    };
    var member = new UnitMember
    {
        UnitId = unit.Id,
        Name = req.MemberName,
        FcmToken = req.FcmToken.Trim()
    };

    db.Units.Add(unit);
    db.Devices.Add(device);
    db.UnitMembers.Add(member);
    await db.SaveChangesAsync();

    return Results.Ok(new { message = "Cadastro realizado!", unitId = unit.Id, mac = macNormalized });
});

app.MapPost("/api/alerts", async (AlertTriggerRequest req, AppDbContext db) =>
{
    var macNormalized = req.MacAddress.Trim().ToUpperInvariant();

    var device = await db.Devices
        .Include(d => d.Unit)
        .ThenInclude(u => u!.Members)
        .FirstOrDefaultAsync(d => d.MacAddress == macNormalized);

    if (device == null || device.Unit == null)
    {
        return Results.NotFound(new { error = $"Dispositivo {macNormalized} não cadastrado." });
    }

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

app.MapPost("/api/alerts/{id:guid}/ack", async (Guid id, AppDbContext db) =>
{
    var alert = await db.AlertEvents.FindAsync(id);
    if (alert == null)
        return Results.NotFound(new { error = "Alerta não encontrado." });

    if (alert.Status != "ACKNOWLEDGED")
    {
        alert.Status = "ACKNOWLEDGED";
        alert.AcknowledgedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
    }

    return Results.Ok(new { alertId = alert.Id, status = alert.Status, acknowledgedAt = alert.AcknowledgedAt });
});

app.MapGet("/api/alerts/{id:guid}/status", async (Guid id, AppDbContext db) =>
{
    var alert = await db.AlertEvents.FindAsync(id);
    if (alert == null)
        return Results.NotFound(new { error = "Alerta não encontrado." });

    return Results.Ok(new { alertId = alert.Id, status = alert.Status, acknowledgedAt = alert.AcknowledgedAt });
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

record SetupRequest(string UnitName, string MacAddress, string? DeviceLocation, string MemberName, string FcmToken);
record AlertTriggerRequest(string MacAddress);
