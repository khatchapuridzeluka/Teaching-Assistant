namespace TeachingAssistant.Application.Contracts;

public record CurrentUserResponse
{
    public required string Email { get; init; }
    public string? Name { get; init; }
    public string? PictureUrl { get; init; }
}
