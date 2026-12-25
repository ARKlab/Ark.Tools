// Copyright (C) 2024 Ark Energy S.r.l. All rights reserved.
// Licensed under the MIT License. See LICENSE file for license information.

using Ark.MediatorFramework.Sample.Core.Tests.Hooks;

using AwesomeAssertions;

using Reqnroll;

namespace Ark.MediatorFramework.Sample.Core.Tests.Steps;

/// <summary>Defines the steps for the stock that the warehouse sends.</summary>
[Binding]
public sealed class BookStockSteps
{
    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(10);
    private readonly SampleTestContext _sampleContext;

    /// <summary>Initializes a new instance of the <see cref="BookStockSteps"/> class.</summary>
    /// <param name="sampleContext">The scenario-owned application.</param>
    public BookStockSteps(SampleTestContext sampleContext)
    {
        _sampleContext = sampleContext;
    }

    /// <summary>Makes the stock handler of a book wait.</summary>
    /// <param name="title">The book title.</param>
    [Given("the stock handler of {string} is slow")]
    public async Task HoldStockHandler(string title)
    {
        _sampleContext.Application.StockHandler.Hold(await _bookIdAsync(title).ConfigureAwait(false));
    }

    /// <summary>Lets the stock handler of a book continue.</summary>
    /// <param name="title">The book title.</param>
    [When("the stock handler of {string} continues")]
    public async Task ContinueStockHandler(string title)
    {
        _sampleContext.Application.StockHandler.Continue(await _bookIdAsync(title).ConfigureAwait(false));
    }

    /// <summary>Sends the messages in one transaction of the warehouse.</summary>
    /// <param name="table">The stock of the books.</param>
    [When("the warehouse sends the book stock")]
    public async Task SendBookStock(Table table)
    {
        var messages = new List<SetBookStockRequest>();
        foreach (var row in table.CreateSet<StockRow>())
        {
            messages.Add(new SetBookStockRequest
            {
                BookId = await _bookIdAsync(row.Title).ConfigureAwait(false),
                Quantity = row.Quantity,
                Revision = row.Revision,
            });
        }

        await _sampleContext.Application.SendFromWarehouseAsync(messages).ConfigureAwait(false);
    }

    /// <summary>Asserts the order in which the handler started the messages of a book.</summary>
    /// <param name="title">The book title.</param>
    /// <param name="revisions">The expected revisions.</param>
    [Then("the stock messages of {string} were handled in the order {string}")]
    public async Task StockMessagesWereHandledInOrder(string title, string revisions)
    {
        var bookId = await _bookIdAsync(title).ConfigureAwait(false);
        string.Join(", ", _sampleContext.Application.StockHandler.StartedRevisions(bookId)).Should().Be(revisions);
    }

    /// <summary>Asserts the stored stock.</summary>
    /// <param name="table">The expected stock.</param>
    [Then("the book stock is")]
    public async Task BookStockIs(Table table)
    {
        foreach (var expected in table.CreateSet<StockRow>())
            (await _readAsync(expected.Title).ConfigureAwait(false)).Should().Be(expected);
    }

    /// <summary>Waits for the stored stock.</summary>
    /// <param name="table">The expected stock.</param>
    [Then("the book stock becomes")]
    public async Task BookStockBecomes(Table table)
    {
        using var timeout = new CancellationTokenSource(_timeout);
        foreach (var expected in table.CreateSet<StockRow>())
        {
            while (await _readAsync(expected.Title).ConfigureAwait(false) != expected)
                await Task.Delay(TimeSpan.FromMilliseconds(20), timeout.Token).ConfigureAwait(false);
        }
    }

    private async Task<StockRow?> _readAsync(string title)
    {
        var stock = await _sampleContext.Application
            .ReadBookStockAsync(await _bookIdAsync(title).ConfigureAwait(false)).ConfigureAwait(false);
        return stock is null ? null : new StockRow { Title = title, Quantity = stock.Quantity, Revision = stock.Revision };
    }

    private async Task<BookId> _bookIdAsync(string title)
    {
        var page = await _sampleContext.Application.DispatchQueryAsync<Book_SearchQuery.V1, Book.V1.Page>(
            new Book_SearchQuery.V1 { Title = BookTitle.From(title), Limit = 1 }).ConfigureAwait(false);
        return page.Data.Should().ContainSingle().Subject.Id;
    }

    private sealed record StockRow
    {
        public string Title { get; init; } = string.Empty;

        public int Quantity { get; init; }

        public long Revision { get; init; }
    }
}
