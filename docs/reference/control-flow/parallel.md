PARALLEL runs enclosed statements concurrently on a thread pool. Useful for independent I/O-bound operations such as loading from multiple sources or running independent queries.

Syntax:
  PARALLEL BEGIN
    <statement1>;
    <statement2>;
    ...
  END;

  PARALLEL FOR @i = <start> TO <end> [STEP <n>] BEGIN
    <statement>;
    ...
  END;

`PARALLEL (n)` runs at most `n` branches at the same time.

All statements inside the block start at the same time. PARALLEL waits for all of them to complete before continuing. If any statement throws an error, the block re-throws after the remaining statements finish.

```sql
-- Load three sources at the same time
PARALLEL BEGIN
  SELECT * INTO #orders FROM SalesDB.dbo.Orders;
  SELECT * INTO #employees FROM HRDB.dbo.Employees;
  SELECT * INTO #customers FROM CRMDB.dbo.Customers;
END;

-- Two independent aggregations concurrently
PARALLEL BEGIN
  SELECT region, SUM(amount) AS total INTO #by_region FROM #orders GROUP BY region;
  SELECT month, SUM(amount) AS total INTO #by_month FROM #orders GROUP BY month;
END;
```

`PARALLEL FOR` runs its block once for each number, and the iterations can overlap. The numbers follow the rules of [FOR](for.md). `CONTINUE` ends one iteration. `BREAK` is an error, because other iterations already run.

## Variables

Each branch starts with its own copy of the variables. After the block, a variable has the value from the last branch that set it, in the order of the script or of the loop numbers.

A sum over the branches, such as `SET @total = @total + 1`, would lose the values of the other branches, so it is an error. Insert the values into a `#temp` table, and add them up after the block:

```sql
CREATE TABLE #counts (n INT);
PARALLEL FOR @i = 1 TO 10 BEGIN
  INSERT INTO #counts (n) VALUES (@i);
END;
SELECT SUM(n) AS total FROM #counts;
```

## Tables

The branches share the tables. They can all `INSERT` into the same `#temp` table, but the order of the rows is not fixed. If two branches `UPDATE`, `DELETE` or `MERGE` the same `#temp` table at the same time, the statement stops with an error. Don't read a table in one branch while another branch changes it.

References:
- [Control Flow](README.md)
