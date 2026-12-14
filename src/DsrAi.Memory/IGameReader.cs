using DsrAi.Core;

namespace DsrAi.Memory;

public interface IGameReader : IDisposable
{
    GameSnapshot Poll();
    nint GameWindowHandle { get; }
    string FormatDiagnostics();
}
