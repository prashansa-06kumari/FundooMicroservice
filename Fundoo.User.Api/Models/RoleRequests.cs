using System.ComponentModel.DataAnnotations;

namespace Fundoo.User.Api.Models;

public class UpdateUserRoleRequest
{
    [Required]
    public string Role { get; set; } = string.Empty;
}

public class BootstrapAdminRequest
{
    [Required]
    [EmailAddress]
    public string Email { get; set; } = string.Empty;

    [Required]
    public string BootstrapKey { get; set; } = string.Empty;
}
