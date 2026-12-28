using System.Security.Cryptography;
using System.Text;

namespace BuildingEngine.Companies;

/// <summary>What a role may do. The names are stored with each company's roles.</summary>
public static class Can
{
    /// <summary>See every project of the company, not only those one is a member of.</summary>
    public const string AllProjects = "project.all";
    public const string ManageProjects = "project.manage";
    public const string ManageUsers = "users.manage";
    public const string EditPlans = "plan.edit";
    public const string ApprovePlans = "plan.approve";
    public const string EditCatalog = "catalog.edit";
    public const string ViewCosts = "cost.view";
    public const string ApproveCosts = "cost.approve";
    public const string EditPrices = "price.edit";
    public const string Publish = "publish";
    public const string AnswerRequests = "requests.answer";

    public static readonly string[] All =
        [AllProjects, ManageProjects, ManageUsers, EditPlans, ApprovePlans, EditCatalog, ViewCosts, ApproveCosts, EditPrices, Publish, AnswerRequests];
}

public sealed record RoleTemplate(string Name, string Description, string[] Permissions, bool IsOwner = false);

/// <summary>The roles a new company starts with; it can change them and add its own.</summary>
public static class DefaultRoles
{
    public static readonly RoleTemplate[] All =
    [
        new("Pronar", "I bën të gjitha: ekipin, çmimet, aprovimet dhe postimin.", Can.All, IsOwner: true),
        new("Menaxher projekti", "Krijon projekte, cakton ekipin dhe i ndjek fazat.",
            [Can.AllProjects, Can.ManageProjects, Can.EditPlans, Can.ViewCosts, Can.EditPrices, Can.Publish, Can.AnswerRequests]),
        new("Arkitekt", "Ngarkon planet, i kontrollon komponentet e lexuara dhe i ndan banesat.", [Can.EditPlans]),
        new("Arkitekt përgjegjës", "E kontrollon projektin e lexuar dhe e aprovon ose e kthen.", [Can.AllProjects, Can.EditPlans, Can.ApprovePlans, Can.AnswerRequests]),
        new("Inxhinier konstruktiv", "Jep normat e betonit dhe të armaturës (kg/m², m³/m²).", [Can.EditPlans, Can.EditCatalog, Can.ViewCosts]),
        new("Inxhinier i instalimeve", "Kontrollon ujin, kanalizimin, rrymën dhe ngrohjen.", [Can.EditPlans]),
        new("Preventivues", "Mban katalogun me çmime dhe e llogarit koston e ndërtimit.", [Can.AllProjects, Can.EditCatalog, Can.ViewCosts]),
        new("Agjent shitjesh", "Vendos çmimet e banesave dhe u përgjigjet klientëve.", [Can.AllProjects, Can.EditPrices, Can.AnswerRequests]),
    ];
}

/// <summary>The signed-in user.</summary>
public sealed record Caller(Guid UserId, Guid CompanyId, string Name, string Email, string Role, IReadOnlyList<string> Permissions, string CompanyName, string Slug, bool Person = false)
{
    public bool Has(string permission) => Permissions.Contains(permission);

    public void Require(string permission)
    {
        if (!Has(permission))
        {
            throw new RefusedException(StatusCodes.Status403Forbidden, "Roli juaj nuk e lejon këtë veprim.");
        }
    }
}

/// <summary>A request that cannot be done, with the reason the user reads.</summary>
public sealed class RefusedException(int status, string message) : Exception(message)
{
    public int Status { get; } = status;

    public static RefusedException Missing(string what) => new(StatusCodes.Status404NotFound, $"{what} nuk u gjet.");

    public static RefusedException Invalid(string why) => new(StatusCodes.Status400BadRequest, why);

    public static RefusedException Conflict(string why) => new(StatusCodes.Status409Conflict, why);
}

/// <summary>Random tokens (sessions, invitations, a client's request link). Only their hash is stored.</summary>
public static class Token
{
    public static string New() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));

    public static string Hash(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
}

public static class Check
{
    /// <summary>The text without outer spaces; refused when empty or too long.</summary>
    public static string Text(string? value, string name, int max = 200)
    {
        var text = value?.Trim() ?? "";
        return text.Length == 0 ? throw RefusedException.Invalid($"Shkruani: {name}.")
            : text.Length > max ? throw RefusedException.Invalid($"{name}: më së shumti {max} shkronja.")
            : text;
    }

    public static string Optional(string? value, string name, int max = 2000)
    {
        var text = value?.Trim() ?? "";
        return text.Length > max ? throw RefusedException.Invalid($"{name}: më së shumti {max} shkronja.") : text;
    }

    public static decimal? Price(decimal? value) =>
        value is < 0 or > 1_000_000_000 ? throw RefusedException.Invalid("Çmimi duhet të jetë 0 ose më shumë.") : value;
}
