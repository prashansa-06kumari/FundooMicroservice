namespace Fundoo.User.Domain;

/// <summary>
/// System-wide Role definitions for Role-Based Access Control (RBAC).
/// Strictly limited to User and Admin.
/// </summary>
public static class Roles
{
    public const string User = "User";
    public const string Admin = "Admin";

    public static readonly string[] All = { User, Admin };

    public static bool IsValid(string? role) =>
        !string.IsNullOrWhiteSpace(role) &&
        All.Any(r => string.Equals(r, role.Trim(), StringComparison.OrdinalIgnoreCase));

    public static string Normalize(string? role) =>
        All.FirstOrDefault(r => string.Equals(r, role?.Trim(), StringComparison.OrdinalIgnoreCase))
        ?? User;
}
