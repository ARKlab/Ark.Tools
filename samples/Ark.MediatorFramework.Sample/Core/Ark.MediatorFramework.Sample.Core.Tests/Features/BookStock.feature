Feature: Book stock
    The warehouse sends the stock of the books. The messages of one book are handled in order.

    Background:
        Given I create books with
            | Title | Author  | Genre   |
            | Dune  | Herbert | Fiction |
            | Emma  | Austen  | Fiction |

    Rule: Each message of a book waits for the previous one

        Scenario: Handle the messages of each book in order
            When the warehouse sends the book stock
                | Title | Quantity | Revision |
                | Dune  | 10       | 1        |
                | Emma  | 5        | 1        |
                | Dune  | 9        | 2        |
                | Dune  | 8        | 3        |
                | Emma  | 4        | 2        |
                | Dune  | 7        | 4        |
            And I wait for the background bus to be idle and the outbox to be empty
            Then the stock messages of "Dune" were handled in the order "1, 2, 3, 4"
            And the stock messages of "Emma" were handled in the order "1, 2"
            And the book stock is
                | Title | Quantity | Revision |
                | Dune  | 7        | 4        |
                | Emma  | 4        | 2        |

        Scenario: A slow book does not hold the other books
            Given the stock handler of "Dune" is slow
            When the warehouse sends the book stock
                | Title | Quantity | Revision |
                | Dune  | 10       | 1        |
                | Dune  | 9        | 2        |
                | Emma  | 5        | 1        |
                | Emma  | 4        | 2        |
            Then the book stock becomes
                | Title | Quantity | Revision |
                | Emma  | 4        | 2        |
            And the stock messages of "Dune" were handled in the order "1"
            When the stock handler of "Dune" continues
            Then the book stock becomes
                | Title | Quantity | Revision |
                | Dune  | 9        | 2        |

    Rule: An older revision does not replace a newer one

        Scenario: Ignore a repeated message
            When the warehouse sends the book stock
                | Title | Quantity | Revision |
                | Dune  | 10       | 1        |
                | Dune  | 9        | 2        |
                | Dune  | 10       | 1        |
            And I wait for the background bus to be idle and the outbox to be empty
            Then the stock messages of "Dune" were handled in the order "1, 2, 1"
            And the book stock is
                | Title | Quantity | Revision |
                | Dune  | 9        | 2        |
