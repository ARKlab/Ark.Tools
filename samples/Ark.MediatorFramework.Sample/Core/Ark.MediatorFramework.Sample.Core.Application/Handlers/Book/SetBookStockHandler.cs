// Copyright (C) 2024 Ark Energy S.r.l. All rights reserved.
// Licensed under the MIT License. See LICENSE file for license information.

using Ark.Tools.Core;
using Ark.Tools.Solid;

namespace Ark.MediatorFramework.Sample.Core.Application.Handlers;

/// <summary>Stores the stock of a book.</summary>
public sealed class SetBookStockHandler : ICommandHandler<SetBookStockRequest>
{
    private readonly ISampleDataContextFactory _factory;

    /// <summary>Initializes a new instance of the <see cref="SetBookStockHandler"/> class.</summary>
    /// <param name="factory">The data context factory.</param>
    public SetBookStockHandler(ISampleDataContextFactory factory)
    {
        _factory = factory;
    }

    /// <inheritdoc />
    public async Task ExecuteAsync(SetBookStockRequest command, CancellationToken ctk = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        var context = await _factory.CreateAsync(ctk).ConfigureAwait(false);
        await using var __ctx = context.ConfigureAwait(false);
        _ = await context.ReadBookAsync(command.BookId, ctk).ConfigureAwait(false)
            ?? throw new EntityNotFoundException($"Book '{command.BookId}' was not found.");
        // Ordered delivery does not stop a repeated message, or a handler that lost its lock. The stored revision does.
        await context.SaveBookStockAsync(
            new BookStock { BookId = command.BookId, Quantity = command.Quantity, Revision = command.Revision },
            ctk).ConfigureAwait(false);
        await context.CommitAsync(ctk).ConfigureAwait(false);
    }
}
