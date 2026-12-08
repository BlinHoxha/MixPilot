using System.ComponentModel.DataAnnotations;

namespace MixPilot.Contracts;

public sealed class SaveEnergyProfileRequest : IValidatableObject
{
    [Required] public string Name { get; init; } = "";
    [Required] public EnergyPointRequest[] Points { get; init; } = [];
    public int ExpectedRevision { get; init; }

    public IEnumerable<ValidationResult> Validate(ValidationContext context)
    {
        foreach (var error in EnergyProfileName.Validate(Name)) yield return error;
        if (Points is not null)
            foreach (var error in EnergyPointsValidator.Validate(Points, nameof(Points))) yield return error;
    }
}

public sealed class DuplicateEnergyProfileRequest : IValidatableObject
{
    [Required] public string Name { get; init; } = "";
    public IEnumerable<ValidationResult> Validate(ValidationContext context) => EnergyProfileName.Validate(Name);
}

internal static class EnergyProfileName
{
    internal static IEnumerable<ValidationResult> Validate(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Trim().Length > 100 || name.Any(char.IsControl))
            yield return new("Name must contain 1 to 100 characters after trimming and no control characters.", ["Name"]);
    }
}

public sealed record EnergyProfileResponse(Guid Id, string Name, IReadOnlyList<EnergyPointRequest> Points,
    int Revision, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);
