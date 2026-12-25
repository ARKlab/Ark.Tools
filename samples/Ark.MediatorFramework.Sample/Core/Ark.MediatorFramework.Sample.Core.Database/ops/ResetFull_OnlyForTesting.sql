CREATE PROCEDURE [ops].[ResetFull_OnlyForTesting]
    @areYouReallySure BIT = 0
AS
BEGIN
    SET NOCOUNT ON;
    IF @areYouReallySure = 1
    BEGIN
        DELETE FROM [dbo].[Outbox];
        DELETE FROM [dbo].[Audit];
        DELETE FROM [dbo].[BookPrintProcess];
        DELETE FROM [dbo].[ReadingActivity];
        DELETE FROM [dbo].[BookReview];
        DELETE FROM [dbo].[BookStock];
        DELETE FROM [dbo].[Book];
    END
END
