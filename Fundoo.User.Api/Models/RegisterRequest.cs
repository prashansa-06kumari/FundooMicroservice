using System.ComponentModel.DataAnnotations;
using Fundoo.User.Domain;

namespace Fundoo.User.Api.Models;

public class RegisterRequest
{
    [Required]
    [MaxLength(100)]
    public string FirstName { get; set; } = string.Empty;

    [Required]
    [MaxLength(100)]
    public string LastName { get; set; } = string.Empty;

    [Required]
    [EmailAddress]
    public string Email { get; set; } = string.Empty;

    [Required]
    [MinLength(8)]
    public string Password { get; set; } = string.Empty;

    /// <summary>
    /// Optional RBAC role: User (default), Moderator, or Admin.
    /// </summary>
    public string? Role { get; set; } = Roles.User;
}
