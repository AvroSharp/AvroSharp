using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading.Tasks;
using AvroSharp.Confluent.Tests;
using KafkaFlow;
using test.shop;
using static AvroSharp.Confluent.Tests.TestData;

namespace AvroSharp.KafkaFlow.Tests;

/// <summary>
/// The consumer middleware that <c>AddSchemaRegistryAvroSharpDeserializer</c> adds (KafkaFlow's
/// <c>DeserializerConsumerMiddleware</c> with AvroSharp's deserializer), driven without a broker (#215).
/// </summary>
public class MiddlewareTests
{
    [Test]
    public async Task Tombstones_AndEmptyValues_ReachTheNextMiddlewareAsNull()
    {
        using var registry = new InMemorySchemaRegistry();
        var middleware = Deserializer(registry);
        IMessageContext? tombstone = null;
        IMessageContext? empty = null;

        await middleware.Invoke(new ConsumedMessage(null, Topic(), "k-1"), context => { tombstone = context; return Task.CompletedTask; });
        await middleware.Invoke(new ConsumedMessage(Array.Empty<byte>(), Topic(), "k-2"), context => { empty = context; return Task.CompletedTask; });

        await Assert.That(tombstone!.Message.Value).IsNull();
        await Assert.That(tombstone.Message.Key).IsEqualTo("k-1");
        await Assert.That(empty!.Message.Value).IsNull();
        await Assert.That(empty.Message.Key).IsEqualTo("k-2");
    }

    [Test]
    public async Task ConcurrentWorkers_ShareOneMiddleware()
    {
        // KafkaFlow creates a middleware once per consumer, and its workers call it at the same time: messages of two
        // types on two topics, on many threads, each reach the next middleware as their own value.
        using var registry = new InMemorySchemaRegistry();
        var (orders, carts) = (Topic(), Topic());
        var serializer = new AvroSharpKafkaFlowSerializer(registry);
        var order = await KafkaFlowSerializerTests.Serialize(serializer, NewOrder(), orders);
        var cart = await KafkaFlowSerializerTests.Serialize(serializer, new Cart { Owner = "Ada" }, carts);
        var middleware = Deserializer(registry, typeof(Order), typeof(Cart));
        var seen = new ConcurrentBag<object>();

        await Task.WhenAll(Enumerable.Range(0, 400).Select(i => Task.Run(() =>
            middleware.Invoke(i % 2 == 0 ? new ConsumedMessage(order, orders) : new ConsumedMessage(cart, carts), context =>
            {
                seen.Add(context.Message.Value);
                return Task.CompletedTask;
            }))));

        await Assert.That(seen.Count).IsEqualTo(400);
        await Assert.That(seen.OfType<Order>().Count()).IsEqualTo(200);
        await Assert.That(seen.OfType<Cart>().Count(c => string.Equals(c.Owner, "Ada", StringComparison.Ordinal))).IsEqualTo(200);
        foreach (var read in seen.OfType<Order>().Take(3))
        {
            await KafkaFlowSerializerTests.AssertIsNewOrder(read);
        }
    }

    // The middleware as a consumer's builder creates it.
    private static IMessageMiddleware Deserializer(InMemorySchemaRegistry registry, params Type[] types)
    {
        var middlewares = new ConsumerMiddlewares();
        if (types.Length == 0)
        {
            middlewares.AddSchemaRegistryAvroSharpDeserializer<Order>();
        }
        else
        {
            middlewares.AddSchemaRegistryAvroSharpDeserializer(types);
        }

        return middlewares.Factories.Single()(new RegistryResolver(registry));
    }
}
