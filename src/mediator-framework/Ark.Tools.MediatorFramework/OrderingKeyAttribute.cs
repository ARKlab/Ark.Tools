// Copyright (C) 2024 Ark Energy S.r.l. All rights reserved.
// Licensed under the MIT License. See LICENSE file for license information.

namespace Ark.Tools.MediatorFramework;

/// <summary>Marks the property of a message or event contract that groups messages for ordered delivery.</summary>
/// <remarks>
/// Messages with the same key are delivered one at a time, in the order they were sent, to a participant that sets
/// <see cref="MessagingParticipantAttribute.OrderedDelivery"/>. The property is a public, non-nullable
/// <see cref="string"/>, <see cref="Guid"/>, <see cref="int"/>, <see cref="long"/> or a value object over one of them.
/// Brokers and operators can read the key, so it must not identify a person or carry a secret.
/// </remarks>
[AttributeUsage(AttributeTargets.Property, AllowMultiple = false)]
public sealed class OrderingKeyAttribute : Attribute;
