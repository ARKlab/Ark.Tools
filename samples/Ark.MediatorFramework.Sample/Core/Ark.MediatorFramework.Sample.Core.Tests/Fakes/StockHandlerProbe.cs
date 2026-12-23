// Copyright (C) 2024 Ark Energy S.r.l. All rights reserved.
// Licensed under the MIT License. See LICENSE file for license information.

using System.Collections.Concurrent;

using Ark.Tools.Solid;

namespace Ark.MediatorFramework.Sample.Core.Tests.Fakes;

/// <summary>Records the stock messages that reach their handler, and can hold the handler of one book.</summary>
public sealed class StockHandlerProbe
{
    private readonly ConcurrentQueue<SetBookStockRequest> _started = new();
    private readonly ConcurrentDictionary<BookId, TaskCompletionSource> _held = new();

    /// <summary>Gets the revisions of a book whose handler started, in that order.</summary>
    /// <param name="bookId">The book.</param>
    /// <returns>The revisions.</returns>
    public IReadOnlyList<long> StartedRevisions(BookId bookId)
    {
        return _started.Where(message => message.BookId == bookId).Select(static message => message.Revision).ToArray();
    }

    /// <summary>Makes the handler of a book wait.</summary>
    /// <param name="bookId">The book.</param>
    public void Hold(BookId bookId)
    {
        _held[bookId] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>Lets the handler of a book continue.</summary>
    /// <param name="bookId">The book.</param>
    public void Continue(BookId bookId)
    {
        _held[bookId].SetResult();
    }

    /// <summary>Records a start, and waits when the book is held.</summary>
    /// <param name="message">The message.</param>
    /// <param name="ctk">The cancellation token.</param>
    public async Task StartAsync(SetBookStockRequest message, CancellationToken ctk)
    {
        ArgumentNullException.ThrowIfNull(message);
        _started.Enqueue(message);
        if (_held.TryGetValue(message.BookId, out var held))
            await held.Task.WaitAsync(ctk).ConfigureAwait(false);
    }
}

/// <summary>Reports each start of the stock handler to the probe.</summary>
/// <param name="inner">The application handler.</param>
/// <param name="probe">The scenario-owned probe.</param>
public sealed class ProbedStockHandler(ICommandHandler<SetBookStockRequest> inner, StockHandlerProbe probe)
    : ICommandHandler<SetBookStockRequest>
{
    /// <inheritdoc />
    public async Task ExecuteAsync(SetBookStockRequest command, CancellationToken ctk = default)
    {
        await probe.StartAsync(command, ctk).ConfigureAwait(false);
        await inner.ExecuteAsync(command, ctk).ConfigureAwait(false);
    }
}
