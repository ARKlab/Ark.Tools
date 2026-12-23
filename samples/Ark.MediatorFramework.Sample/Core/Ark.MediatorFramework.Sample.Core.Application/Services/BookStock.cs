// Copyright (C) 2024 Ark Energy S.r.l. All rights reserved.
// Licensed under the MIT License. See LICENSE file for license information.

namespace Ark.MediatorFramework.Sample.Core.Application.Services;

/// <summary>Describes the copies of a book in the warehouse.</summary>
public sealed record BookStock
{
    /// <summary>Gets the book.</summary>
    public BookId BookId { get; init; }

    /// <summary>Gets the number of copies.</summary>
    public int Quantity { get; init; }

    /// <summary>Gets the revision of the last message that changed the stock.</summary>
    public long Revision { get; init; }
}
