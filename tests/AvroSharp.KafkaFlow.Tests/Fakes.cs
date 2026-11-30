using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Confluent.SchemaRegistry;
using KafkaFlow;
using KafkaFlow.Configuration;

namespace AvroSharp.KafkaFlow.Tests;

/// <summary>KafkaFlow's dependency resolver, with only the schema registry, as <c>WithSchemaRegistry</c> registers it.</summary>
internal sealed class RegistryResolver(ISchemaRegistryClient? registry) : IDependencyResolver
{
    public object Resolve(Type type) => type == typeof(ISchemaRegistryClient) ? registry! : null!;

    public IEnumerable<object> ResolveAll(Type type) => [Resolve(type)];

    public IDependencyResolverScope CreateScope() => throw new NotSupportedException();
}

/// <summary>A consumer's middlewares: keeps the factories added, to create the middlewares later.</summary>
internal sealed class ConsumerMiddlewares : IConsumerMiddlewareConfigurationBuilder
{
    public List<Func<IDependencyResolver, IMessageMiddleware>> Factories { get; } = [];

    public IDependencyConfigurator DependencyConfigurator => throw new NotSupportedException();

    public IConsumerMiddlewareConfigurationBuilder Add<T>(Factory<T> factory, MiddlewareLifetime lifetime = MiddlewareLifetime.ConsumerOrProducer)
        where T : class, IMessageMiddleware
    {
        Factories.Add(resolver => factory(resolver));
        return this;
    }

    public IConsumerMiddlewareConfigurationBuilder Add<T>(MiddlewareLifetime lifetime = MiddlewareLifetime.ConsumerOrProducer)
        where T : class, IMessageMiddleware => throw new NotSupportedException();

    public IConsumerMiddlewareConfigurationBuilder AddAtBeginning<T>(Factory<T> factory, MiddlewareLifetime lifetime = MiddlewareLifetime.ConsumerOrProducer)
        where T : class, IMessageMiddleware => throw new NotSupportedException();

    public IConsumerMiddlewareConfigurationBuilder AddAtBeginning<T>(MiddlewareLifetime lifetime = MiddlewareLifetime.ConsumerOrProducer)
        where T : class, IMessageMiddleware => throw new NotSupportedException();
}

/// <summary>A producer's middlewares: keeps the factories added, to create the middlewares later.</summary>
internal sealed class ProducerMiddlewares : IProducerMiddlewareConfigurationBuilder
{
    public List<Func<IDependencyResolver, IMessageMiddleware>> Factories { get; } = [];

    public IDependencyConfigurator DependencyConfigurator => throw new NotSupportedException();

    public IProducerMiddlewareConfigurationBuilder Add<T>(Factory<T> factory, MiddlewareLifetime lifetime = MiddlewareLifetime.ConsumerOrProducer)
        where T : class, IMessageMiddleware
    {
        Factories.Add(resolver => factory(resolver));
        return this;
    }

    public IProducerMiddlewareConfigurationBuilder Add<T>(MiddlewareLifetime lifetime = MiddlewareLifetime.ConsumerOrProducer)
        where T : class, IMessageMiddleware => throw new NotSupportedException();

    public IProducerMiddlewareConfigurationBuilder AddAtBeginning<T>(Factory<T> factory, MiddlewareLifetime lifetime = MiddlewareLifetime.ConsumerOrProducer)
        where T : class, IMessageMiddleware => throw new NotSupportedException();

    public IProducerMiddlewareConfigurationBuilder AddAtBeginning<T>(MiddlewareLifetime lifetime = MiddlewareLifetime.ConsumerOrProducer)
        where T : class, IMessageMiddleware => throw new NotSupportedException();
}

/// <summary>A consumed message: its value, and the topic, which the deserializer middleware reads from the consumer context.</summary>
internal sealed class ConsumedMessage(object? value, string topic = "t", object? key = null) : IMessageContext
{
    public ConsumedMessage(byte[] value)
        : this((object)value)
    {
    }

    public Message Message { get; } = new(key!, value!);

    public IMessageHeaders Headers { get; } = new MessageHeaders();

    public IConsumerContext ConsumerContext { get; } = TopicContext.For(topic);

    public IProducerContext ProducerContext => throw new NotSupportedException();

    public IReadOnlyCollection<string> Brokers => [];

    public IDependencyResolver DependencyResolver => throw new NotSupportedException();

    public IDictionary<string, object> Items { get; } = new Dictionary<string, object>(StringComparer.Ordinal);

    public IMessageContext SetMessage(object key, object value) => new ConsumedMessage(value, topic, key);
}

/// <summary>
/// A consumer context with only its topic. A proxy rather than a class, since KafkaFlow 4.2 added members (with types
/// 4.0 doesn't have) to the interface, and the tests also build against 4.0.
/// </summary>
[SuppressMessage("Performance", "CA1812:Avoid uninstantiated internal classes", Justification = "DispatchProxy.Create instantiates it.")]
[SuppressMessage("Performance", "CA1852:Seal internal types", Justification = "DispatchProxy derives the proxy from it.")]
internal class TopicContext : DispatchProxy
{
    private string _topic = string.Empty;

    public static IConsumerContext For(string topic)
    {
        var context = DispatchProxy.Create<IConsumerContext, TopicContext>();
        ((TopicContext)(object)context)._topic = topic;
        return context;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
        string.Equals(targetMethod?.Name, "get_Topic", StringComparison.Ordinal) ? _topic : throw new NotSupportedException(targetMethod?.Name);
}
