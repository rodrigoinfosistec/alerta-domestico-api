using Microsoft.EntityFrameworkCore;

namespace AlertaDomesticoApi;

public static class AdminEndpoints
{
    public static void MapAdminEndpoints(this WebApplication app)
    {
        app.MapGet("/api/units", async (AppDbContext db) =>
        {
            var units = await db.Units
                .Include(u => u.Devices)
                .Include(u => u.Members)
                .OrderByDescending(u => u.CreatedAt)
                .Select(u => new
                {
                    u.Id,
                    u.Name,
                    u.InviteCode,
                    u.EscalationSeconds,
                    u.IsActive,
                    devices = u.Devices.Select(d => new { d.Id, d.MacAddress, d.LocationName, d.LastSeenAt }),
                    members = u.Members.OrderBy(m => m.PriorityOrder).ThenBy(m => m.Name)
                        .Select(m => new { m.Id, m.Name, m.PriorityOrder })
                })
                .ToListAsync();

            return Results.Ok(units);
        });

        app.MapPost("/api/units", async (CreateUnitRequest req, AppDbContext db) =>
        {
            var code = string.IsNullOrWhiteSpace(req.InviteCode)
                ? $"CASA-{Random.Shared.Next(1000, 9999)}"
                : req.InviteCode.Trim().ToUpperInvariant();

            if (await db.Units.AnyAsync(u => u.InviteCode == code))
                return Results.BadRequest(new { error = "Já existe uma unidade com este código de convite." });

            var unit = new Unit
            {
                Name = req.Name.Trim(),
                InviteCode = code,
                EscalationSeconds = req.EscalationSeconds is >= 10 ? req.EscalationSeconds.Value : 30
            };

            db.Units.Add(unit);
            await db.SaveChangesAsync();
            return Results.Ok(unit);
        });

        app.MapPatch("/api/units/{id:guid}", async (Guid id, UpdateUnitRequest req, AppDbContext db) =>
        {
            var unit = await db.Units.FindAsync(id);
            if (unit == null) return Results.NotFound();

            if (!string.IsNullOrWhiteSpace(req.Name)) unit.Name = req.Name.Trim();
            if (req.EscalationSeconds is >= 10) unit.EscalationSeconds = req.EscalationSeconds.Value;

            await db.SaveChangesAsync();
            return Results.Ok(unit);
        });

        app.MapPost("/api/units/{unitId:guid}/devices", async (Guid unitId, AddDeviceRequest req, AppDbContext db) =>
        {
            var unit = await db.Units.FindAsync(unitId);
            if (unit == null) return Results.NotFound(new { error = "Unidade não encontrada." });

            var mac = req.MacAddress.Trim().ToUpperInvariant();
            if (await db.Devices.AnyAsync(d => d.MacAddress == mac))
                return Results.BadRequest(new { error = "Este endereço MAC já está cadastrado em outra unidade." });

            var device = new Device
            {
                UnitId = unitId,
                MacAddress = mac,
                LocationName = string.IsNullOrWhiteSpace(req.LocationName) ? "Botão Principal" : req.LocationName.Trim()
            };

            db.Devices.Add(device);
            await db.SaveChangesAsync();
            return Results.Ok(new { device.Id, device.MacAddress, device.LocationName });
        });

        app.MapDelete("/api/devices/{id:guid}", async (Guid id, AppDbContext db) =>
        {
            var device = await db.Devices.FindAsync(id);
            if (device == null) return Results.NotFound();
            db.Devices.Remove(device);
            await db.SaveChangesAsync();
            return Results.Ok();
        });

        app.MapPatch("/api/members/{id:guid}/priority", async (Guid id, UpdatePriorityRequest req, AppDbContext db) =>
        {
            var member = await db.UnitMembers.FindAsync(id);
            if (member == null) return Results.NotFound();

            member.PriorityOrder = Math.Max(1, req.PriorityOrder);
            await db.SaveChangesAsync();
            return Results.Ok(new { member.Id, member.Name, member.PriorityOrder });
        });

        app.MapDelete("/api/members/{id:guid}", async (Guid id, AppDbContext db) =>
        {
            var member = await db.UnitMembers.FindAsync(id);
            if (member == null) return Results.NotFound();
            db.UnitMembers.Remove(member);
            await db.SaveChangesAsync();
            return Results.Ok();
        });
    }
}

public record CreateUnitRequest(string Name, string? InviteCode, int? EscalationSeconds);
public record UpdateUnitRequest(string? Name, int? EscalationSeconds);
public record AddDeviceRequest(string MacAddress, string? LocationName);
public record UpdatePriorityRequest(int PriorityOrder);
