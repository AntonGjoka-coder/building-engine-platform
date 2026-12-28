using System.Globalization;
using System.Net.Mail;
using System.Text;
using Microsoft.AspNetCore.Identity;
using Npgsql;

namespace BuildingEngine.Companies;

public sealed record RegisterRequest(string? Company, string? Name, string? Email, string? Password, bool Person = false);

public sealed record SignInRequest(string? Email, string? Password);

public sealed record InviteRequest(string? Name, string? Email, Guid RoleId);

public sealed record AcceptRequest(string? Password);

public sealed record UserRequest(Guid RoleId, bool Active);

public sealed record RoleRequest(string? Name, string? Description, string[]? Permissions);

/// <summary>Companies, their users and roles, and who is signed in.</summary>
public sealed class Accounts(Db db)
{
    public const string Cookie = "company_session";
    private static readonly TimeSpan SessionLength = TimeSpan.FromDays(14);
    private static readonly PasswordHasher<string> Hasher = new();

    /// <summary>Checked when no user has the e-mail, so an unknown one answers as slowly as a wrong password.</summary>
    private static readonly string NoUser = Hasher.HashPassword("", Token.New());

    /// <summary>A new company with its default roles, its starting catalog and its owner, signed in.</summary>
    public async Task<string> RegisterAsync(RegisterRequest request, CancellationToken ct)
    {
        if (request.Person)
        {
            return await RegisterPersonAsync(request, ct);
        }

        var company = Check.Text(request.Company, "emri i kompanisë", 80);
        var name = Check.Text(request.Name, "emri juaj");
        var email = Email(request.Email);
        var password = Password(request.Password);
        var slug = await FreeSlugAsync(company, ct);
        Guid companyId = Guid.NewGuid(), userId = Guid.NewGuid();
        var roles = DefaultRoles.All.Select((r, i) => (Id: Guid.NewGuid(), Role: r, Position: i)).ToList();
        var statements = new List<(string, object?[])> { ("INSERT INTO companies (id, name, slug) VALUES ($1, $2, $3)", [companyId, company, slug]) };
        statements.AddRange(roles.Select(r => ("INSERT INTO roles (id, company_id, name, description, permissions, is_owner, position) VALUES ($1, $2, $3, $4, $5, $6, $7)",
            new object?[] { r.Id, companyId, r.Role.Name, r.Role.Description, r.Role.Permissions, r.Role.IsOwner, r.Position })));
        statements.Add(("INSERT INTO users (id, company_id, role_id, name, email, password_hash) VALUES ($1, $2, $3, $4, $5, $6)",
            [userId, companyId, roles.Single(r => r.Role.IsOwner).Id, name, email, Hasher.HashPassword("", password)]));
        statements.AddRange(Catalog.Seed(companyId));
        try
        {
            await db.TogetherAsync(statements, ct);
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw RefusedException.Conflict(e.ConstraintName == "users_email" ? "Ky email është i regjistruar. Hyni me të." : "Emri i kompanisë sapo u zu. Provoni përsëri.");
        }

        return await StartSessionAsync(userId, ct);
    }

    /// <summary>Someone who sells their own home. The dash keeps their link name apart from every company's.</summary>
    private async Task<string> RegisterPersonAsync(RegisterRequest request, CancellationToken ct)
    {
        var name = Check.Text(request.Name, "emri juaj", 80);
        var email = Email(request.Email);
        var password = Password(request.Password);
        Guid companyId = Guid.NewGuid(), roleId = Guid.NewGuid(), userId = Guid.NewGuid();
        try
        {
            await db.TogetherAsync(
            [
                ("INSERT INTO companies (id, name, slug, person) VALUES ($1, $2, $3, true)", [companyId, name, $"individ-{companyId:N}"]),
                ("INSERT INTO roles (id, company_id, name, permissions, is_owner) VALUES ($1, $2, 'Individ', $3, true)", [roleId, companyId, Array.Empty<string>()]),
                ("INSERT INTO users (id, company_id, role_id, name, email, password_hash) VALUES ($1, $2, $3, $4, $5, $6)", [userId, companyId, roleId, name, email, Hasher.HashPassword("", password)]),
            ], ct);
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw RefusedException.Conflict("Ky email është i regjistruar. Hyni me të.");
        }

        return await StartSessionAsync(userId, ct);
    }

    public async Task<string> SignInAsync(SignInRequest request, CancellationToken ct)
    {
        var user = await db.FirstAsync("SELECT id, password_hash FROM users WHERE lower(email) = lower($1) AND active AND password_hash IS NOT NULL",
            r => new { Id = r.GetGuid(0), Hash = r.GetString(1) }, ct, request.Email?.Trim() ?? "");
        var result = Hasher.VerifyHashedPassword("", user?.Hash ?? NoUser, request.Password ?? "");
        return user is null || result == PasswordVerificationResult.Failed
            ? throw new RefusedException(StatusCodes.Status401Unauthorized, "Emaili ose fjalëkalimi nuk është i saktë.")
            : await StartSessionAsync(user.Id, ct);
    }

    public Task SignOutAsync(string token, CancellationToken ct) => db.ExecuteAsync("DELETE FROM sessions WHERE token_hash = $1", ct, Token.Hash(token));

    public Task<Caller?> CallerAsync(string token, CancellationToken ct) => db.FirstAsync("""
        SELECT u.id, u.company_id, u.name, u.email, r.name, r.permissions, c.name, c.slug, c.person
        FROM sessions s JOIN users u ON u.id = s.user_id JOIN roles r ON r.id = u.role_id JOIN companies c ON c.id = u.company_id
        WHERE s.token_hash = $1 AND s.expires_at > now() AND u.active
        """, r => new Caller(r.GetGuid(0), r.GetGuid(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetFieldValue<string[]>(5), r.GetString(6), r.GetString(7), r.GetBoolean(8)), ct, Token.Hash(token));

    public async Task<object> TeamAsync(Caller caller, CancellationToken ct) => new
    {
        users = await db.ListAsync("""
            SELECT u.id, u.name, u.email, u.role_id, r.name, u.active, u.password_hash IS NULL FROM users u JOIN roles r ON r.id = u.role_id
            WHERE u.company_id = $1 ORDER BY u.created_at
            """, r => new { Id = r.GetGuid(0), Name = r.GetString(1), Email = r.GetString(2), RoleId = r.GetGuid(3), Role = r.GetString(4), Active = r.GetBoolean(5), Invited = r.GetBoolean(6) }, ct, caller.CompanyId),
        roles = await db.ListAsync("SELECT id, name, description, permissions, is_owner FROM roles WHERE company_id = $1 ORDER BY position, name",
            r => new { Id = r.GetGuid(0), Name = r.GetString(1), Description = r.GetString(2), Permissions = r.GetFieldValue<string[]>(3), IsOwner = r.GetBoolean(4) }, ct, caller.CompanyId),
        permissions = Can.All,
    };

    /// <summary>A user without a password yet, and the token of the link where they choose it.</summary>
    public async Task<string> InviteAsync(Caller caller, InviteRequest request, CancellationToken ct)
    {
        caller.Require(Can.ManageUsers);
        await RequireRoleAsync(caller, request.RoleId, ct);
        var token = Token.New();
        try
        {
            await db.ExecuteAsync("INSERT INTO users (id, company_id, role_id, name, email, invite_hash, invite_until) VALUES ($1, $2, $3, $4, $5, $6, now() + interval '7 days')", ct,
                Guid.NewGuid(), caller.CompanyId, request.RoleId, Check.Text(request.Name, "emri"), Email(request.Email), Token.Hash(token));
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw RefusedException.Conflict("Ky email është i regjistruar tashmë.");
        }

        return token;
    }

    /// <summary>A fresh link for someone whose invitation ran out or who forgot the password. Their old sessions end.</summary>
    public async Task<string> RenewInviteAsync(Caller caller, Guid userId, CancellationToken ct)
    {
        caller.Require(Can.ManageUsers);
        await RequireNotOwnerAsync(caller, userId, ct);
        var token = Token.New();
        await db.TogetherAsync(
        [
            ("UPDATE users SET invite_hash = $3, invite_until = now() + interval '7 days', password_hash = NULL WHERE id = $1 AND company_id = $2", [userId, caller.CompanyId, Token.Hash(token)]),
            ("DELETE FROM sessions WHERE user_id = $1", [userId]),
        ], ct);
        return token;
    }

    public async Task<object> InvitationAsync(string token, CancellationToken ct) =>
        await db.FirstAsync("SELECT u.name, u.email, c.name FROM users u JOIN companies c ON c.id = u.company_id WHERE u.invite_hash = $1 AND u.invite_until > now() AND u.active",
            r => new { Name = r.GetString(0), Email = r.GetString(1), Company = r.GetString(2) }, ct, Token.Hash(token)) ?? throw RefusedException.Missing("Ftesa");

    public async Task<string> AcceptAsync(string token, AcceptRequest request, CancellationToken ct)
    {
        var password = Password(request.Password);
        var user = await db.ListAsync("UPDATE users SET password_hash = $2, invite_hash = NULL, invite_until = NULL WHERE invite_hash = $1 AND invite_until > now() AND active RETURNING id",
            r => r.GetGuid(0), ct, Token.Hash(token), Hasher.HashPassword("", password));
        return user.Count == 0 ? throw RefusedException.Missing("Ftesa") : await StartSessionAsync(user[0], ct);
    }

    public async Task ChangeUserAsync(Caller caller, Guid userId, UserRequest request, CancellationToken ct)
    {
        caller.Require(Can.ManageUsers);
        await RequireNotOwnerAsync(caller, userId, ct);
        await RequireRoleAsync(caller, request.RoleId, ct);
        await db.ExecuteAsync("UPDATE users SET role_id = $3, active = $4 WHERE id = $1 AND company_id = $2", ct, userId, caller.CompanyId, request.RoleId, request.Active);
    }

    public async Task SaveRoleAsync(Caller caller, Guid? id, RoleRequest request, CancellationToken ct)
    {
        caller.Require(Can.ManageUsers);
        var name = Check.Text(request.Name, "emri i rolit", 60);
        var description = Check.Optional(request.Description, "përshkrimi", 300);
        var permissions = (request.Permissions ?? []).Distinct().ToArray();
        if (permissions.Except(Can.All).Any())
        {
            throw RefusedException.Invalid("Leje e panjohur.");
        }

        // Nobody hands out more than they hold.
        if (permissions.Any(p => !caller.Has(p)))
        {
            throw new RefusedException(StatusCodes.Status403Forbidden, "Nuk mund të jepni leje që nuk i keni vetë.");
        }

        try
        {
            var changed = id is null
                ? await db.ExecuteAsync("INSERT INTO roles (id, company_id, name, description, permissions) VALUES ($1, $2, $3, $4, $5)", ct, Guid.NewGuid(), caller.CompanyId, name, description, permissions)
                : await db.ExecuteAsync("UPDATE roles SET name = $3, description = $4, permissions = $5 WHERE id = $1 AND company_id = $2 AND NOT is_owner", ct, id, caller.CompanyId, name, description, permissions);
            if (changed == 0)
            {
                throw RefusedException.Conflict("Ky rol nuk ndryshohet.");
            }
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw RefusedException.Conflict("Një rol me këtë emër ekziston.");
        }
    }

    // Letter by letter: the service runs without the system's language data, where a text cannot be taken apart into letters and accents.
    private const string Accented = "ëçáàâäãåéèêíìîïóòôöõúùûüýñšžčćđğşı";
    private const string Plain = "ecaaaaaaeeeiiiiooooouuuuynszccdgsi";

    /// <summary>The company's name as it stands in its link: "Antoni Commerce" is AntoniCommerce.</summary>
    internal static string Slug(string company)
    {
        var slug = new StringBuilder();
        var start = true;
        foreach (var letter in company)
        {
            var c = Accented.IndexOf(char.ToLowerInvariant(letter), StringComparison.Ordinal) is >= 0 and var at ? char.IsUpper(letter) ? char.ToUpperInvariant(Plain[at]) : Plain[at] : letter;
            if (char.IsAsciiLetterOrDigit(c))
            {
                slug.Append(start ? char.ToUpperInvariant(c) : c);
                start = false;
            }
            else
            {
                start = true;
            }
        }

        return slug.Length == 0 ? "Kompania" : slug.ToString();
    }

    private async Task<string> FreeSlugAsync(string company, CancellationToken ct)
    {
        var slug = Slug(company);
        var taken = (await db.ListAsync("SELECT lower(slug) FROM companies WHERE lower(slug) LIKE lower($1) || '%'", r => r.GetString(0), ct, slug)).ToHashSet();
        var free = slug;
        for (var n = 2; taken.Contains(free.ToLowerInvariant()); n++)
        {
            free = slug + n.ToString(CultureInfo.InvariantCulture);
        }

        return free;
    }

    private async Task<string> StartSessionAsync(Guid userId, CancellationToken ct)
    {
        var token = Token.New();
        await db.TogetherAsync(
        [
            ("DELETE FROM sessions WHERE expires_at < now()", []),
            ("INSERT INTO sessions (token_hash, user_id, expires_at) VALUES ($1, $2, $3)", [Token.Hash(token), userId, DateTimeOffset.UtcNow + SessionLength]),
        ], ct);
        return token;
    }

    /// <summary>A role of the company that gives nothing the caller does not hold.</summary>
    private async Task RequireRoleAsync(Caller caller, Guid roleId, CancellationToken ct)
    {
        var permissions = await db.FirstAsync("SELECT permissions FROM roles WHERE id = $1 AND company_id = $2", r => r.GetFieldValue<string[]>(0), ct, roleId, caller.CompanyId)
            ?? throw RefusedException.Missing("Roli");
        if (permissions.Any(p => !caller.Has(p)))
        {
            throw new RefusedException(StatusCodes.Status403Forbidden, "Nuk mund të jepni një rol me më shumë leje se tuajat.");
        }
    }

    private async Task RequireNotOwnerAsync(Caller caller, Guid userId, CancellationToken ct)
    {
        var owner = await db.FirstAsync("SELECT r.is_owner FROM users u JOIN roles r ON r.id = u.role_id WHERE u.id = $1 AND u.company_id = $2", r => (object)r.GetBoolean(0), ct, userId, caller.CompanyId)
            ?? throw RefusedException.Missing("Përdoruesi");
        if ((bool)owner)
        {
            throw RefusedException.Conflict("Pronari nuk ndryshohet këtu.");
        }
    }

    private static string Email(string? value)
    {
        var email = Check.Text(value, "email");
        return MailAddress.TryCreate(email, out var parsed) && parsed.Address == email ? email : throw RefusedException.Invalid("Emaili nuk është i saktë.");
    }

    private static string Password(string? value) =>
        value is { Length: >= 10 and <= 200 } ? value : throw RefusedException.Invalid("Fjalëkalimi duhet të ketë së paku 10 shkronja.");
}
