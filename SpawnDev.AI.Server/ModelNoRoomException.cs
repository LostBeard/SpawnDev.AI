using ILGPU.Runtime.Cuda;
using ILGPU.Runtime.OpenCL;
using SpawnDev.ILGPU.WebGPU;

namespace SpawnDev.AI.Server;

/// <summary>
/// The memory of the device or of the computer was not enough to load a model, after idle models had made room. Nothing of it stays loaded. The router answers with the code <c>model_room</c>.
/// <para>Chrome on Windows often gives no error on a full card: it moves memory to the computer's own, and everything gets slow. No exception tells about that.</para>
/// </summary>
public sealed class ModelNoRoomException(string model, Exception inner) : InvalidOperationException($"There is not enough memory to load '{model}': {inner.Message}", inner)
{
    /// <summary>The model that was to be loaded.</summary>
    public string Model { get; } = model;

    /// <summary>Whether a load failed because memory was missing, and not for a fault in the model or its file.</summary>
    internal static bool Is(Exception ex)
    {
        for (Exception? e = ex; e != null; e = e.InnerException)
            if (e is OutOfMemoryException or WebGPUOutOfMemoryException || e is CudaException { Error: nameof(CudaError.CUDA_ERROR_OUT_OF_MEMORY) } || e is CLException { Error: CLError.CL_MEM_OBJECT_ALLOCATION_FAILURE })
                return true;
        return false;
    }
}
