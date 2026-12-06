using MixPilot.Contracts;

namespace MixPilot.Application.Abstractions.Services;

public interface ILiveService
{
    Task<LiveNextResponse> Next(LiveNextRequest request, CancellationToken ct);
}
