using System.Runtime.InteropServices;
using System.Text;

namespace BSpeak.Infrastructure.Speech;

/// <param name="Software">The device is the CPU pretending to be a GPU (llvmpipe, SwiftShader): no faster than the CPU backend.</param>
public sealed record VulkanDevice(string Name, bool Software);

/// <param name="Loader">The Vulkan loader is installed, which comes with a graphics driver.</param>
public sealed record VulkanDevices(bool Loader, IReadOnlyList<VulkanDevice> Devices)
{
    /// <summary>The devices Whisper could run on: ggml skips software ones.</summary>
    public IEnumerable<VulkanDevice> Gpus => Devices.Where(d => !d.Software);
}

/// <summary>
/// Asks Vulkan which devices this machine has, before anything is downloaded or loaded. Only a screening: it sees
/// that a driver offers a device, not that Whisper will run on it. <see cref="GgmlDevices"/> says what was really used.
/// </summary>
internal static unsafe class VulkanProbe
{
    private static readonly Lazy<VulkanDevices> Cached = new(Query);

    /// <summary>This machine's devices, asked once per process.</summary>
    public static VulkanDevices Devices => Cached.Value;

    private static readonly VulkanDevices None = new(false, []);

    private static VulkanDevices Query()
    {
        // The Vulkan structures below are laid out for 64-bit processes, the only ones the GPU build exists for.
        if (OperatingSystem.IsMacOS() || IntPtr.Size != 8) return None;
        if (!NativeLibrary.TryLoad(OperatingSystem.IsWindows() ? "vulkan-1.dll" : "libvulkan.so.1", out var vulkan)) return None;
        // The loader stays loaded: Whisper uses it next.
        var found = new VulkanDevices(true, []);
        if (!NativeLibrary.TryGetExport(vulkan, "vkCreateInstance", out var create)
            || !NativeLibrary.TryGetExport(vulkan, "vkDestroyInstance", out var destroy)
            || !NativeLibrary.TryGetExport(vulkan, "vkEnumeratePhysicalDevices", out var enumerate)
            || !NativeLibrary.TryGetExport(vulkan, "vkGetPhysicalDeviceProperties", out var properties)) return found;

        // VkInstanceCreateInfo, 64 bytes: sType 1 and everything else zero (no layers, no extensions).
        var info = stackalloc byte[64];
        new Span<byte>(info, 64).Clear();
        *(uint*)info = 1;
        IntPtr instance;
        if (((delegate* unmanaged<byte*, IntPtr, IntPtr*, int>)create)(info, IntPtr.Zero, &instance) != 0) return found;
        try
        {
            uint count = 16;
            var handles = stackalloc IntPtr[16];
            // VK_INCOMPLETE (5) means there are more than 16, which is enough to know.
            if (((delegate* unmanaged<IntPtr, uint*, IntPtr*, int>)enumerate)(instance, &count, handles) is not (0 or 5)) return found;
            var devices = new List<VulkanDevice>();
            // VkPhysicalDeviceProperties is 824 bytes: deviceType is at 16 and deviceName, 256 bytes, at 20.
            var buffer = stackalloc byte[1024];
            for (var i = 0; i < count; i++)
            {
                new Span<byte>(buffer, 1024).Clear();
                ((delegate* unmanaged<IntPtr, byte*, void>)properties)(handles[i], buffer);
                var name = new ReadOnlySpan<byte>(buffer + 20, 256);
                const uint cpu = 4; // VK_PHYSICAL_DEVICE_TYPE_CPU
                devices.Add(new VulkanDevice(Encoding.UTF8.GetString(name[..Math.Max(0, name.IndexOf((byte)0))]), *(uint*)(buffer + 16) == cpu));
            }
            return new VulkanDevices(true, devices);
        }
        finally { ((delegate* unmanaged<IntPtr, IntPtr, void>)destroy)(instance, IntPtr.Zero); }
    }
}

/// <summary>
/// The devices the loaded Whisper library itself found. whisper.cpp runs on the first GPU in this list and on the CPU
/// when there is none, whatever library was loaded, so this is the answer to "is the GPU in use".
/// </summary>
internal static unsafe class GgmlDevices
{
    /// <summary>The GPU whisper.cpp picks, from the libraries in <paramref name="libraryDir"/>, which must be the loaded ones.</summary>
    /// <returns>Known is false when the libraries could not be asked; Gpu is null when they found none.</returns>
    public static (bool Known, string? Gpu) FirstGpu(string libraryDir)
    {
        static string FileName(string name) => OperatingSystem.IsWindows() ? $"{name}.dll" : OperatingSystem.IsMacOS() ? $"lib{name}.dylib" : $"lib{name}.so";
        // Already loaded by Whisper.net, so this only finds them again.
        if (!NativeLibrary.TryLoad(Path.Combine(libraryDir, FileName("ggml-whisper")), out var registry)
            || !NativeLibrary.TryLoad(Path.Combine(libraryDir, FileName("ggml-base-whisper")), out var core)
            || !NativeLibrary.TryGetExport(registry, "ggml_backend_dev_count", out var count)
            || !NativeLibrary.TryGetExport(registry, "ggml_backend_dev_get", out var get)
            || !NativeLibrary.TryGetExport(core, "ggml_backend_dev_type", out var type)
            || !NativeLibrary.TryGetExport(core, "ggml_backend_dev_description", out var description)) return (false, null);

        var devices = ((delegate* unmanaged<nuint>)count)();
        for (nuint i = 0; i < devices; i++)
        {
            var device = ((delegate* unmanaged<nuint, IntPtr>)get)(i);
            // ggml_backend_dev_type: 0 is the CPU, 1 a GPU, 2 an integrated GPU, 3 an accelerator used beside the CPU.
            if (((delegate* unmanaged<IntPtr, int>)type)(device) is not (1 or 2)) continue;
            return (true, Marshal.PtrToStringUTF8(((delegate* unmanaged<IntPtr, IntPtr>)description)(device)) ?? "GPU");
        }
        return (true, null);
    }
}
