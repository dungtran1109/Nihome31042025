using System.ComponentModel.DataAnnotations;

namespace NihomeBackend.Models.DTOs.Requests.Auth;

public sealed class GoogleWorkspaceLoginRequest
{
    [Required]
    [StringLength(4096)]
    public string Code { get; set; } = string.Empty;

    [Required]
    [StringLength(128)]
    public string State { get; set; } = string.Empty;
}
