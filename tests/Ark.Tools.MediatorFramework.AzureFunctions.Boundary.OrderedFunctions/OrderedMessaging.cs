// Copyright (C) 2024 Ark Energy S.r.l. All rights reserved.
// Licensed under the MIT License. See LICENSE file for license information.

using Ark.Tools.MediatorFramework.AzureFunctions.Boundary.OrderedFunctions;
using Ark.Tools.Solid;

[assembly: Ark.Tools.MediatorFramework.AzureFunctions.MessagingFunctionsHost(
    typeof(OrderedWorkParticipant),
    Ark.Tools.MediatorFramework.AzureFunctions.MessagingFunctionsTriggerBinding.ServiceBus,
    ConnectionConfigurationKey = "OrderedMessaging")]

namespace Ark.Tools.MediatorFramework.AzureFunctions.Boundary.OrderedFunctions;

/// <summary>What the handler does with a message.</summary>
public enum WorkAction
{
    /// <summary>Completes.</summary>
    Complete,

    /// <summary>Fails the first time, and completes the second time.</summary>
    FailOnce,

    /// <summary>Runs for longer than the lock of the queue.</summary>
    OutlastLock,

    /// <summary>Stops the worker process.</summary>
    StopProcess
}

/// <summary>One numbered message of a key.</summary>
[Message(Name = "ordered_work")]
public sealed record OrderedWork : ICommand<OrderedWork>
{
    /// <summary>Gets the ordering key.</summary>
    [OrderingKey]
    public int Key { get; init; }

    /// <summary>Gets the position of the message in its key.</summary>
    public int Number { get; init; }

    /// <summary>Gets what the handler does.</summary>
    public WorkAction Action { get; init; }
}

/// <summary>Sends the messages.</summary>
[MessagingParticipant(
    Serializers = new[] { SerializationProtocol.Json },
    DefaultSerializer = SerializationProtocol.Json)]
public sealed partial class WorkSenderParticipant;

/// <summary>Handles the messages in order in the Functions app.</summary>
[MessagingParticipant(
    Processes = new[] { typeof(OrderedWork) },
    Serializers = new[] { SerializationProtocol.Json },
    DefaultSerializer = SerializationProtocol.Json,
    Retry = typeof(OrderedWorkRetryPolicy),
    OrderedDelivery = true)]
public sealed partial class OrderedWorkParticipant;

/// <summary>Allows three attempts.</summary>
public sealed class OrderedWorkRetryPolicy : IMessagingRetryPolicy
{
    /// <inheritdoc />
    public int MaximumDeliveryCount => 2;

    /// <inheritdoc />
    public bool SecondLevelRetriesEnabled => false;

    /// <inheritdoc />
    public TimeSpan MaximumHandlerDuration => TimeSpan.FromMinutes(1);

    /// <inheritdoc />
    public TimeSpan RetryDelay => TimeSpan.Zero;
}

/// <summary>The test creates the queue, so that it can choose the lock duration.</summary>
[MessagingNetwork(
    Members = new[] { typeof(WorkSenderParticipant), typeof(OrderedWorkParticipant) },
    Requires = MessagingCapabilities.SendReceive | MessagingCapabilities.OrderedDelivery,
    MaximumSchedulingDelaySeconds = 60,
    ResourceLifecycle = MessagingResourceLifecycle.External)]
public sealed partial class OrderedWorkNetwork;
