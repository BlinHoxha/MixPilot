namespace MixPilot.Domain;

public sealed class EnergyProfile : OwnedEntity
{
    private string name = "";
    public string Name
    {
        get => name;
        set { name = value.Trim(); NormalizedName = name.ToUpperInvariant(); }
    }
    public string NormalizedName { get; private set; } = "";
    public EnergyPoint[] Points { get; set; } = [];
}
