using System.Diagnostics.CodeAnalysis;
using Morion.Graphics.Surface;

namespace Morion.Graphics.Hardware;

public interface IHardwareGraphicsBackendFactory
{
    string BackendName { get; }
    bool IsAvailable { get; }

    bool TryCreateBackend(int width, int height, [NotNullWhen(true)] out IGraphicsBackend? backend);
}
