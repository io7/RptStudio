using System.IO;
using System.Runtime.Serialization.Json;

namespace RptStudio.VisualStudio;

// The worker expects dictionaries as JSON objects, including prompt ranges and link parameters.
internal static class EngineJson
{
    internal static byte[] Serialize<T>(T data)
    {
        using var json = new MemoryStream();
        var settings = new DataContractJsonSerializerSettings { UseSimpleDictionaryFormat = true };
        new DataContractJsonSerializer(typeof(T), settings).WriteObject(json, data);
        return json.ToArray();
    }

    internal static T Deserialize<T>(byte[] data)
    {
        using var json = new MemoryStream(data);
        var settings = new DataContractJsonSerializerSettings { UseSimpleDictionaryFormat = true };
        return (T)new DataContractJsonSerializer(typeof(T), settings).ReadObject(json)!;
    }
}
