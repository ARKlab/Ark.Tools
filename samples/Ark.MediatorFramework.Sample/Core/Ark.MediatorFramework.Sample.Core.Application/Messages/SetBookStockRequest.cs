// Copyright (C) 2024 Ark Energy S.r.l. All rights reserved.
// Licensed under the MIT License. See LICENSE file for license information.

using Ark.Tools.Solid;

namespace Ark.MediatorFramework.Sample.Core.Application.Messages;

/// <summary>Sets the number of copies of a book in the warehouse.</summary>
/// <remarks>
/// This message shows ordered delivery. It carries the full quantity and a revision, so the revision check of the
/// handler alone would also be sufficient.
/// </remarks>
[Message(Name = "books/book-stock.set")]
public sealed record SetBookStockRequest : ICommand<SetBookStockRequest>
{
    /// <summary>Gets the book. Messages of one book are handled one at a time, and different books in parallel.</summary>
    [OrderingKey]
    public BookId BookId { get; init; }

    /// <summary>Gets the number of copies.</summary>
    public int Quantity { get; init; }

    /// <summary>Gets the revision of the stock at the sender, which increases with each change of the book.</summary>
    public long Revision { get; init; }
}
