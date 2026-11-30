using System.Text.Json.Serialization;

namespace Westyx.Nexus;

/// <summary>
/// Internal - the source-generated serializer metadata for every type the SDK puts
/// on, or reads off, the wire.
/// </summary>
/// <remarks>
/// Every JSON call routes through this rather than through the reflection-based
/// serializer, which is what makes the package usable from a trimmed or Native AOT
/// application: the reflection overloads are annotated
/// <c>[RequiresUnreferencedCode]</c> and <c>[RequiresDynamicCode]</c>, so calling
/// them produced IL2026 and IL3050 at every site and the DTOs' properties could be
/// trimmed away underneath them.
///
/// <para>
/// A type added to the wire has to be added here too, or its serialization throws at
/// run time on the AOT path while continuing to work under <c>dotnet run</c>. That is
/// also why nothing in the SDK serialises an anonymous type.
/// </para>
/// </remarks>
[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = false)]
[JsonSerializable(typeof(SyncResponse))]
[JsonSerializable(typeof(EvaluateAbRequest))]
[JsonSerializable(typeof(EvaluateAbResponse))]
[JsonSerializable(typeof(SetSecretRequest))]
[JsonSerializable(typeof(TokenExchangeRequest))]
[JsonSerializable(typeof(TokenExchangeResponse))]
[JsonSerializable(typeof(AwsIamExchangeRequest))]
[JsonSerializable(typeof(AzureImdsResponse))]
[JsonSerializable(typeof(DevCredentialsDocument))]
internal sealed partial class NexusJsonContext : JsonSerializerContext;
