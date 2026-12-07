namespace SmartCore.Identity;

public sealed record OwnerProvisioningEligibility(Guid PersonId, Guid OrganizationId, string DisplayName, string Status);

public sealed class OwnerProvisioningReadiness(Database db)
{
    public async Task<OwnerProvisioningEligibility?> Get(Guid personId)
    {
        await using var connection = await db.Source.OpenConnectionAsync();
        var row = await connection.One("""
            SELECT p.id AS person_id, r.organization_id, p.display_name
            FROM persons p
            JOIN registrations r ON r.person_id = p.id
            JOIN credentials c ON c.person_id = p.id
            JOIN initial_credential_winners w ON w.registration_id = r.id
            JOIN memberships m ON m.id = r.membership_id
            JOIN organizations o ON o.id = r.organization_id
            WHERE p.id = @person
              AND p.status = 'Active'
              AND r.status = 'Ready'
              AND r.ready_at IS NOT NULL
              AND r.ready_fact_id IS NOT NULL
              AND c.id = r.winner_id
              AND c.status = 'Active'
              AND w.person_id = p.id
              AND w.credential_id = c.id
              AND w.phase = 'ReadyAcknowledged'
              AND w.acknowledged_fact_id = r.ready_fact_id
              AND m.person_id = p.id
              AND m.organization_id = r.organization_id
              AND m.role = 'Owner'
              AND m.status = 'Active'
              AND o.status = 'Active'
            """, ("person", personId));
        return row is null ? null : new(
            row.Get<Guid>("person_id"),
            row.Get<Guid>("organization_id"),
            row.Get<string>("display_name"),
            "Ready");
    }
}
