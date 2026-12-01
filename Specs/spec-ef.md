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
  
  // LIQUOR methods to define what to get
  public fun get(columns)              // columns to collect, with names
  public fun from(source)              // tables or datasets
  public fun distinct()
  public fun where(condition)          // conditions on rows
  public fun having(condition)         // conditions on groups
  public fun groupby(columns)          // grouping
  public fun sort(columns)             // sorting
  public fun limit(start, amount)      // first(amount), offset(start) as aliases
  public fun with(name, query)         // named subquery
  public fun param(name, value)        // parameters
  public fun union(query)
  public fun intersect(query)
  public fun except(query)
  public fun run()                     // executes the chain  
  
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



## Query language
A uniform and simplified SQL text that is parsed and then transformed to the real SQL of the target db. More readable and standardized, predictable but not 100% the same, so devs are aware of the difference, hence `get` instead of `select`. Close enough to be learnt in a few days by who knows SQL.

* Fields are defined with the type that will be collected
* Join is part of the `from`, because it creates the temporary tables that are then read
* We just need to map to the SQL of the target db
* Needs the "data language" and parameters

~~~
Dataset res = datasource.run("get a from b")
Get id, name, comment, lastupdate from comments
Get comment from comments where lastipdate > 2026/01/01
~~~

Dropped as a format ("I really doubt we will use this format"):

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

## Names
LIQUOR: Language Implementing Queries, Understood Only Roughly (started as a joke replacement for LINQ; it can stay). Dql is a candidate name for the text form.

## Open items
* How to define and set parameters
* How to add/alter data
* How to delete data
* How to define a schema for a DataSource (that will be a DataDestination)
* The actual EF for the LIQUOR
* The actual LINQ (if any) for the LIQUOR