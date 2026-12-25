using FirebaseAdmin;
using FirebaseAdmin.Messaging;
using Microsoft.EntityFrameworkCore;

namespace AlertaDomesticoApi;

public class AlertEscalationWorker : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<AlertEscalationWorker> _logger;

    public AlertEscalationWorker(IServiceScopeFactory scopeFactory, ILogger<AlertEscalationWorker> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ProcessPendingAlertsAsync(stoppingToken);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Erro no worker de escalonamento de alertas.");
            }

            await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
        }
    }

    private async Task ProcessPendingAlertsAsync(CancellationToken ct)
    {
        if (FirebaseApp.DefaultInstance == null) return;

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var activeAlerts = await db.AlertEvents
            .Where(a => a.Status == "TRIGGERED" && !a.AllNotifiedFallback)
            .ToListAsync(ct);

        if (activeAlerts.Count == 0) return;

        foreach (var alert in activeAlerts)
        {
            var unit = await db.Units
                .Include(u => u.Members)
                .FirstOrDefaultAsync(u => u.Id == alert.UnitId, ct);

            if (unit == null) continue;

            var orderedMembers = unit.Members
                .Where(m => !string.IsNullOrWhiteSpace(m.FcmToken))
                .OrderBy(m => m.PriorityOrder)
                .ThenBy(m => m.Name)
                .ToList();

            if (orderedMembers.Count == 0) continue;

            var interval = Math.Max(10, unit.EscalationSeconds);
            var elapsedSeconds = (DateTime.UtcNow - alert.TriggeredAt).TotalSeconds;
            var desiredStep = (int)Math.Floor(elapsedSeconds / interval) + 1;

            if (desiredStep <= alert.CurrentEscalationStep) continue;

            if (desiredStep <= orderedMembers.Count)
            {
                var nextMember = orderedMembers[desiredStep - 1];
                alert.CurrentEscalationStep = desiredStep;
                await db.SaveChangesAsync(ct);

                await SendPushAsync(
                    new List<string> { nextMember.FcmToken },
                    $"🚨 EMERGÊNCIA (Prioridade #{desiredStep}) - {unit.Name}",
                    $"Ninguém atendeu ainda! Botão acionado em: {alert.DeviceLocation}",
                    alert.Id
                );
            }
            else
            {
                var allTokens = orderedMembers.Select(m => m.FcmToken).Distinct().ToList();
                alert.CurrentEscalationStep = orderedMembers.Count + 1;
                alert.AllNotifiedFallback = true;
                await db.SaveChangesAsync(ct);

                await SendPushAsync(
                    allTokens,
                    $"🚨🚨 ALERTA GERAL SEM RESPOSTA - {unit.Name}",
                    $"Nenhum familiar respondeu à fila! Acionado em: {alert.DeviceLocation}",
                    alert.Id
                );
            }
        }
    }

    public static async Task SendPushAsync(List<string> tokens, string title, string body, Guid alertId)
    {
        if (FirebaseApp.DefaultInstance == null || tokens.Count == 0) return;

#pragma warning disable CS0618
        var multicast = new MulticastMessage
        {
            Tokens = tokens,
#pragma warning restore CS0618
            Data = new Dictionary<string, string>
            {
                { "type", "EMERGENCY" },
                { "title", title },
                { "body", body },
                { "alertId", alertId.ToString() }
            },
            Android = new AndroidConfig
            {
                Priority = Priority.High
            }
        };

        await FirebaseMessaging.DefaultInstance.SendEachForMulticastAsync(multicast);
    }
}
