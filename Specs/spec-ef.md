# Dflat Entity Framework

Version 0.0.1 2026/12/01 by CPU

## Many components:
- `datasources` and `datasets`: a datasource is the gateway to a source of data (a database, an Excel file, a collection); every command, data in and out, queries, creation of data and structures if possible, passes through it. A dataset is how the data is accessed: lazy, relying on the underlying source, handing out records.
- `LIQUOR` (Language Implementing Queries, Understood Only Roughly): the part to manage collections and datasets with advanced queries, derived from datasets only. It started as a joke replacement for LINQ.
- `DQL` (candidate name): the uniform and simplified SQL text, with `get` instead of `select`, that is parsed and transformed to the real SQL of the target db.

* Any collection should be able to produce a dataset
* Arrays can still be accessed directly, with the normal map, reduce and sort
* More advanced queries are easy through a dataset and a pain by code
* Only reading is covered for now
* Another 2 weeks project, and specifying just for specifying is worthless

~~~
Dataset<Record> = m as dataset
Dataset<Record> = Dataset db.executesomesql()
~~~

## Datasource and connection
A DataSource is created with a connection, maybe with authentication. Every command (data in and out, queries, creation of data and structures if possible) passes through the datasource. Data is accessed using datasets.

- The connection handles the credentials (if any)
- The connection also handles a way to communicate (named pipe, tcp, smoke signals, etc.)
- An Excel file is a datasource: 1 table per sheet, headers in the top row, all types strings for now

~~~
ds = DataSource(Type.Excel, "\c:\temp\test.xlsx")
dataset<something> a = ds.get("Sheet1")
~~~

## Dataset
A dataset is lazy and relies on the underlying source, probably with pagination and queries. It can have a weak reference to the source and generate a view when needed for the requested part. The source (map or db) may disappear, and the dataset should handle it gracefully, instead of generating exceptions and null pointers.

- Tells what the cursor is (index or not), the size of the window, the number of the window
- Tells the fields/columns returned, with name and type
- Moves to another record and reads the values of a record
- Can update the values of a record or inserts new records if the mapping is 1 to 1

## Rows and column description
**PRELIMINARY**

A dataset has rows and columns. Columns are defined from the LIQUOR or DQL queries, they define the name of the column and the type.
Rows are collected by the dataset and respect the format defined in the columns.

- Every dataset defined what are the columns returned
- Rows are collected lazy, with an iterator
- Pages datasets can handle automatically and explicitely the paging

## Reading a dataset
Datasets work as collections, so they get iterators, and both `next` and `for` work automatically.

~~~
class DatSet : IndexCollection<record> {
  public fun ->IndexIterator<record> getIterator()
  
  
  
  public fun next()
  public fun record item()
  public fun bool hasNext()
  public fun bool getPage(uns pageNumber)
  public fun close()
  
  // LIQUOR methods to define what to get, most of them return themselves after applying the change
  public fun self get(columns)              // columns to collect, with names
  public fun self from(source)              // tables or datasets
  public fun self distinct()
  public fun self where(condition)          // conditions on rows
  public fun self groupby(columns)          // grouping and conditions on groups
  public fun self sort(columns)             // sorting
  public fun self limit(start, amount)      // first(amount), offset(start) as aliases
  public fun self union(DataSet)
  public fun self intersect(DataSet)
  public fun self except(DataSet)
  public fun DataSet run()                  // executes the chain  
  
  public fun DataSet fromDQL(string)        // SQL code in DQL format
  public fun DataSet rawSQL(string)         // raw SQL code
  public fun DataSet param(name, value)     // parameters for dql
}
~~~

Open decision: How to read a value from a row?

## Errors
- A lost connection is an actual error and will generate an exception (`DataSourceConnectionLostException`)
- While iterating over a collection, the source cannot be released (ownership model: a collection being iterated cannot be released), the dataset open views over a source collection, blocking it

## How to define the data to be accessed
Dflat Entity Framework has 2 ways to define the data to be extracted.
One is using a SQL-like syntax **DQL** that is a generalized form of SQL that is then translated to the actual SQL for each target database (and non-database) source. The other is programmatic, using methods and it is called **LIQUOR** and is similar to LINQ.


## LIQUOR
LIQUOR: Language Implementing Queries, Understood Only Roughly (started as a joke replacement for LINQ).
The code-level query part of the Dflat Entity Framework: primitive methods on a `DataSet` to filter, group and limit it from Dflat code, as an alternative to writing the query as DQL text.
It can be used on DataSets and DataSources.

The parts are chained until the `run` is executed.
- Chaining then executing avoids creating a dataset for every step (3 datasets for 3 steps is not efficient)
- The execution creates a new dataset, leaving the original one untouched.

Then either the filtering is done by code (case of in memory collections or files) either a new query is composed and sent to the datasource (case of databases)

### Get
ds.get({ id:user.id, name:user.name, comment: comment.name, date:comment.publicationDate })

~~~
myds.first(5)
myds.where((name){ name != "Tommy" })
Dataset new = ds.where(...).groupby(...).first(...).run()
~~~

### From
Defines the sources of the data. It uses the same DQL syntax and accepts a string, or a dataset plus a string.

- `from(string)`: the sources (tables, joins) written in DQL syntax, with the `on` conditions
- `from(dataset, string)`: a dataset object, with the string giving its alias and its `on` condition
- There is no `.join` method: joins are part of the `from`
- A `from` can be called more than once to add multiple sources
- a dataset can be defined as main and only table or as extra table that join the previous ones

~~~
ds.get{name:user.name}).from("user, comments on usr.id == comm.refusr").from(myDataset, "mds on mds.refusr == user.id")
ds.get{name:userds.name}).from(usersDataset, "userds")


Dataset usersDS = dataSource.get({id:u.id, name:u.name, sal:u.salary}).from("employees as u").run()
Dataset u2 = dataSource.get({name: user.name}).distinct().from(usersDS, "user").run()
~~~

### Distinct
It is used to tell the dataset to not return more than once rows with identical values


### Where
Defines the conditions on the rows to be collected. It takes a lambda written in a special form: the input is declared first, as the list of the qualified columns the condition uses, and the body then uses them normally.

- It works like a lambda, where the parameters are defined in a different way. Captures are possible but only by copying the values.
- The input list is in parentheses and contains qualified column names (`table.column`), so names never clash after a join
- The body is Dflat code, in braces, using the declared columns
- The declared columns tell which columns and types the condition needs

~~~
.where((users.name, comments.comment, users.id, comments.refusr){
  users.name != "john" && comments.comment.len < 1024 && users.id == comments.refusr})
~~~

- Functions used in the lambdas may need to be supported by the database directly, if not all data will be collected and then the filter will be done as code locally.

### Groupby
Defines the grouping of the rows and, optionally, the filter on the groups. It takes a lambda in the same special form as `where`. There is no separate `having`.

- The input list is in parentheses with qualified column names
- A `;` in the input list separates the grouping columns from the columns used only inside aggregates, a second `;` is used to add the standard captures.
- The body, in braces, is the filter on the groups and can be empty, in which case it is a plain grouping
- All the column names that do not appear inthe body of the lambda are considered to be not filtered

~~~
.groupby((user.name, comment.date){ commen.date > 2026/1/1 })
.groupby((users.name ; comments.id){ count(comments.id) > 5 })
~~~

### Sort
Defines the sorting of the rows. There is one expression per sorting field, and when there is more than one they are grouped in an array, in priority order.

- Each expression is a special lambda, like `where`: the input in parentheses (qualified columns) and the body in braces
- An expression can combine several fields, as in SQL
- The direction is marked by a prefix on the body: `<` for ascending, `>` for descending (to try; to confirm)
- The sort form has its own grammar, so the prefix is not an arithmetic operator

~~~
.sort((orders.date){ }) // Sort by date of orders ascending
.sort((orders.date){ > }) // Sort by date of orders ascending
.sort((users.name){ <users.name.toLower() }) // Sort by name of users, lowercase, ascending
.sort((users.name){ >users.name.toLower() }) // Sort by name of users, lowercase, descending
.sort([(users.name){ <users.name.toLower() }, (comments.comment){ >comments.comment.len }]) // Sorts first by name of users, lowercase ascending then by the length of the comments, descending

.sort({ ?<users.name })   // nulls first, values ascending
.sort({ <?users.name })   // nulls last, values ascending
.sort({ >users.name })    // default null placement, values descending
.sort({ >?users.name })    / null last, values descending
~~~

### Boolean operators
Combine the rows of two datasets, as the SQL set operations: union, intersect and except. The operands are datasets (also if not run) and the result is a new dataset.

- `union`, `intersect` and `except` are methods of a dataset that take another dataset
- The columns of the two datasets must match in count and type
- The column names of the result come from the first dataset
- Executed like the other methods: composed into the query when the source is a database, by code otherwise

~~~
dataset1.intersect(dataset2) // AND Does not keep duplicates
dataset1.union(dataset2, false) // OR Does not keep duplciates
dataset1.except(dataset2, true) // REMOVES Keeps the duplicates
~~~



## Query language (DQL)
A uniform and simplified SQL text that is parsed and then transformed to the real SQL of the target db. More readable and standardized, predictable but not 100% the same, so devs are aware of the difference, hence `get` instead of `select`. Close enough to be learnt in a few days by who knows SQL.

- Fields are defined with the type that will be collected
- Join is part of the `from`, because it creates the temporary tables that are then read
- We just need to map to the SQL of the target db
- Needs the "data language" and parameters

~~~
Dataset res = datasource.run("get a from b")
Get id, name, comment, lastupdate from comments
Get comment from comments where lastipdate > 2026/01/01
~~~


~~~
var dset = db.get("i32 id, string name, string comment, data update").from("Comments").where("update > 2006/01/01")
~~~

## Joins
`?` means "can be null", so there is no need to remember which side of a left join is nullable. Grouping is an operation of data while a join is an operation of rows; both are needed. Multiple joins can be difficult. Ambiguous cases to work on later.

~~~
Get user.name, comments.comment from users.id?=comments refusr
Get user.name, comments.comment from users.id=?comments refusr
Get a.ud,b.id.c.id from a,b,c on a.id?=b.ra && b.id?=c.rb
~~~

## Grouping and named queries
Grouping works as in SQL. Groups of groups use a named intermediate query (common table expression), which reads better than nesting.

~~~
NumComms = get usr.name, count(comm.id) as numc from usr.id=?comm.refusr group by usr.name
Get avg(numc) from NumComms group by usr.name where name != "john"
~~~

## Compile time and runtime
While using it we either know the db at compile time, or we need to compile at runtime. Both can probably be done, but not sure yet.



## Open items
* How to define and set parameters
* How to add/alter data
* How to delete data
* How to define a schema for a DataSource (that will be a DataDestination)
* The actual EF for the LIQUOR
* The actual LINQ (if any) for the LIQUOR
