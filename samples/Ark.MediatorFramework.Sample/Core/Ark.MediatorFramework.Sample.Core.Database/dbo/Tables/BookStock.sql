CREATE TABLE [dbo].[BookStock]
(
    [BookId] UNIQUEIDENTIFIER NOT NULL,
    [Quantity] INT NOT NULL,
    [Revision] BIGINT NOT NULL,
    CONSTRAINT [PK_BookStock] PRIMARY KEY CLUSTERED ([BookId]),
    CONSTRAINT [FK_BookStock_Book] FOREIGN KEY ([BookId]) REFERENCES [dbo].[Book]([Id]) ON DELETE CASCADE
);
