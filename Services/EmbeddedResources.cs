using System.IO;
using System.Reflection;
using System.Threading.Tasks;

namespace GVPN.Services;

internal static class EmbeddedResources
{
    private static Assembly Assembly => typeof(EmbeddedResources).Assembly;

    public static async Task<string> ReadTextAsync(string resourceName)
    {
        await using Stream stream = Assembly.GetManifestResourceStream(resourceName)
            ?? throw new FileNotFoundException($"O recurso embutido '{resourceName}' não foi encontrado.");
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync();
    }
}
