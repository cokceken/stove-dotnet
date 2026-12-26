using System.Collections;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avro.Generic;
using Confluent.Kafka;
using Confluent.SchemaRegistry;
using Confluent.SchemaRegistry.Serdes;
using StoveDotnet.SchemaRegistry;

namespace StoveDotnet.Kafka.Avro;

/// <summary>Confluent Avro wire-format values, including generated Apache Avro ISpecificRecord types.</summary>
public sealed class AvroKafkaSerde(Func<ISchemaRegistryClient> client, AvroSerializerConfig? serializerConfig = null, AvroDeserializerConfig? deserializerConfig = null) : IStoveKafkaAsyncSerde
{
    private static readonly JsonSerializerOptions ReadableJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private readonly ConcurrentDictionary<Type, object> _serializers = new();
    private readonly ConcurrentDictionary<Type, object> _deserializers = new();

    /// <inheritdoc />
    public async Task<byte[]> SerializeAsync<T>(T value, SerializationContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var serializer = (AvroSerializer<T>)_serializers.GetOrAdd(typeof(T), _ => new AvroSerializer<T>(client(), serializerConfig ?? new AvroSerializerConfig { AutoRegisterSchemas = false }));
        return await serializer.SerializeAsync(value, context).WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<T> DeserializeAsync<T>(byte[] data, SerializationContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (data.Length < 5 || data[0] != 0) throw new InvalidDataException("Expected Confluent Avro wire format: magic byte 0 followed by a four-byte schema ID.");
        var deserializer = (AvroDeserializer<T>)_deserializers.GetOrAdd(typeof(T), _ => new AvroDeserializer<T>(client(), deserializerConfig));
        return await deserializer.DeserializeAsync(data, false, context).WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The record as JSON, read with the schema it was written with.</summary>
    public async Task<string?> DescribeAsync(byte[] data, SerializationContext context, CancellationToken cancellationToken)
    {
        var record = await DeserializeAsync<GenericRecord>(data, context, cancellationToken).ConfigureAwait(false);
        return ToJson(record)?.ToJsonString(ReadableJson);
    }

    private static JsonNode? ToJson(object? value) => value switch
    {
        null => null,
        GenericRecord record => new JsonObject(record.Schema.Fields.Select(f => KeyValuePair.Create(f.Name, ToJson(record.GetValue(f.Pos))))),
        GenericEnum symbol => JsonValue.Create(symbol.Value),
        GenericFixed binary => JsonValue.Create($"({binary.Value.Length} bytes)"),
        byte[] binary => JsonValue.Create($"({binary.Length} bytes)"),
        string text => JsonValue.Create(text),
        bool flag => JsonValue.Create(flag),
        int number => JsonValue.Create(number),
        long number => JsonValue.Create(number),
        IDictionary map => new JsonObject(map.Cast<DictionaryEntry>().Select(e => KeyValuePair.Create((string)e.Key, ToJson(e.Value)))),
        IEnumerable items => new JsonArray(items.Cast<object?>().Select(ToJson).ToArray()),
        DateTime time => JsonValue.Create(time),
        // The rest are numbers, including NaN and Avro decimals, and logical types: their text is what a reader needs.
        _ => JsonValue.Create(Convert.ToString(value, CultureInfo.InvariantCulture)),
    };
}

/// <summary>Registers the module on a <see cref="StoveBuilder"/> and resolves it from a test context.</summary>
public static class AvroKafkaStoveExtensions
{
    /// <summary>Uses registry-backed Avro values for Publish and all Kafka observation assertions. Register Kafka and the registry first.</summary>
    public static StoveBuilder WithKafkaAvro(this StoveBuilder builder, Action<AvroSerializerConfig>? configureSerializer = null,
        string? kafkaName = null, string? schemaRegistryName = null)
    {
        var registry = builder.GetSystem<SchemaRegistrySystem>(schemaRegistryName);
        var config = new AvroSerializerConfig { AutoRegisterSchemas = false };
        configureSerializer?.Invoke(config);
        builder.GetSystem<KafkaSystem>(kafkaName).Options.AsyncSerde = new AvroKafkaSerde(() => registry.Client, config);
        return builder;
    }

    /// <summary>Registers the schema from a generated Avro type under an explicit subject during setup.</summary>
    public static MigrationCollection<SchemaRegistryMigrationContext> AddAvro<T>(this MigrationCollection<SchemaRegistryMigrationContext> migrations,
        string subject, int order = 0) where T : global::Avro.Specific.ISpecificRecord, new()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subject);
        return migrations.Add(async (context, cancellationToken) =>
        {
            var schema = new Schema(new T().Schema.ToString(), SchemaType.Avro);
            await context.Client.RegisterSchemaAsync(subject, schema).WaitAsync(cancellationToken).ConfigureAwait(false);
        }, order);
    }
}
