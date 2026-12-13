using System.Text;
using dfparser;

namespace dfcompiler;

// Vectors vec<T> (spec 6.8) and the collection traits (spec 6.12), first slice.
// vec<T> is a generic class written in Dflat (VecPrelude) on top of arr<T>: a growable block with a count. The compiler adds it to the program when the
// program mentions vec (AddPrelude) and makes the copy for each element type like for any generic class. The hot paths are not calls: c[i], c[i] = v,
// .len and the for loop are emitted as C that reads the fields of the object directly (VecIndex, VecIndexAssign, EmitForEach), and the members that
// exist on arr (has, indexOf, fill, reverse, sort, sortUnstable) work on a view of the live items (VecView) with the code of the arrays.
// Traits: Iterator (a marker), IndexIterator<Item> (next(); each iterator keeps its own cursor) and IndexCollection<Item> (the length and getIterator()).
// Not built yet: Collection<Item> (needs a generic parent trait), the other collections, views, ownership of the items (the items are not dropped).
public sealed partial class CodeGen {
  bool vecPrelude;
  const int LibraryLine = 2000000000;   // the lines of the Dflat code the compiler adds for its collections (above the lines of every file, SourceMap)

  const string VecPrelude = """
trait Iterator { }

// the cursor is internal to each iterator, the trait fixes only the methods (spec 6.7.1)
trait IndexIterator<Item> : Iterator {
  public fun (Item value, bool isValid) next()
  // optional (spec 6.7): for &x on a collection whose iterator does not write it raises at the start of the loop
  public fun (&Item value, bool isValid) writableNext() {
    throw MissingWritableIteratorForCustomCollectionException("for &x: the iterator of this collection has no writableNext()")
  }
}

// the counter of open iterators and views (spec 6.4, 11.2): private to the trait, so every collection has it and none can change it.
// While it is above zero the size and the order of the collection cannot change (checkUnlocked)
trait Collection<Item> {
  uns iteratorCounter
  unrestricted fun uns get_len()
  unrestricted fun bool has(Item value)
  public fun clear()

  fun acquireIterator() {
    iteratorCounter += 1
  }

  fun checkUnlocked() {
    if iteratorCounter > 0 {
      throw ModifyingIteratedCollectionException("Modifying Iterated Collection Exception")
    }
  }

  // called by the atEnd of the iterators and views (spec 6.4, 12.5)
  asparent fun releaseIterator() { }
    executeAfter {
      if iteratorCounter == 0 {
        throw InvalidIteratorReleaseException("Invalid Iterator Release Exception")
      }
      iteratorCounter -= 1
    }
}

trait IndexCollection<Item> : Collection<Item> {
  public fun IndexIterator<Item> getIterator()
    executeAfter {
      acquireIterator()
    }
}

// the iterator of a vec (spec 6.7): a child of its vec (12.5). While it exists the vec counts it as open (spec 6.4) and cannot change its size;
// its atEnd gives the counter back. An iterator whose vec ended raises UsageOfDestroyedObjectException
public class vecIterator<T>(vec<T> collection as parent) : IndexIterator<T> {
  uns cursor = 0

  replace fun (T value, bool isValid) next() {
    T none
    if cursor >= collection.len {
      return (none, false)
    }
    T item = collection[cursor]
    cursor += 1
    return (item, true)
  }
} atEnd {
  if collection != null {
    collection.releaseIterator()
  }
}

// the iterator of a list: a child of its list that keeps a reference to the current node (spec 6.8.3); one step follows the link, O(1)
public class listIterator<T>(list<T> collection as parent) : IndexIterator<T> {
  u64 node              // the current node: a pointer to a node in the C (CodeGen.List.cs)
  bool started = false

  replace fun (T value, bool isValid) next() {
    T none
    if !this.node_more() {
      return (none, false)
    }
    T item = this.node_value()
    this.node_advance()
    return (item, true)
  }
} atEnd {
  if collection != null {
    collection.releaseIterator()
  }
}

// views (spec 6.5): a read-only part of a collection, no copy. The view of a vec or a list is a child of its collection and counts as open while it
// exists; the view of an arr keeps the array (an arr cannot change its size). c[a..b] makes them (CodeGen.List.cs, ViewExpr)
public class vecView<T>(vec<T> collection as parent, uns start, uns count) {
  public fun uns get_len() { count }

  public fun T read_pos(uns index) {
    if index >= count {
      throw IndexOutOfRangeException("Index Out Of Range Exception")
    }
    return collection[start + index]
  }

  public fun uns indexOf(T value) {
    uns i = 0
    while i < count {
      if collection[start + i] == value {
        return i
      }
      i += 1
    }
    return UNS_NONE
  }

  public fun bool has(T value) {
    return indexOf(value) != UNS_NONE
  }
} atEnd {
  if collection != null {
    collection.releaseIterator()
  }
}

public class listView<T>(list<T> collection as parent, uns start, uns count) {
  public fun uns get_len() { count }

  public fun T read_pos(uns index) {
    if index >= count {
      throw IndexOutOfRangeException("Index Out Of Range Exception")
    }
    return collection[start + index]
  }

  public fun uns indexOf(T value) {
    uns found = collection.indexOfFrom(start, count, value)
    return found
  }

  public fun bool has(T value) {
    return indexOf(value) != UNS_NONE
  }
} atEnd {
  if collection != null {
    collection.releaseIterator()
  }
}

public class arrView<T>(arr<T> items, uns start, uns count) {
  public fun uns get_len() { count }

  public fun T read_pos(uns index) {
    if items.isGone() {
      throw UsageOfDestroyedObjectException("Usage Of Destroyed Object Exception")
    }
    if index >= count {
      throw IndexOutOfRangeException("Index Out Of Range Exception")
    }
    return items[start + index]
  }

  public fun uns indexOf(T value) {
    if items.isGone() {
      throw UsageOfDestroyedObjectException("Usage Of Destroyed Object Exception")
    }
    uns i = 0
    while i < count {
      if items[start + i] == value {
        return i
      }
      i += 1
    }
    return UNS_NONE
  }

  public fun bool has(T value) {
    return indexOf(value) != UNS_NONE
  }
}

// the iterator of an arr<T>
public class arrIterator<T>(arr<T> items) : IndexIterator<T> {
  uns cursor = 0

  replace fun (T value, bool isValid) next() {
    T none
    if items.isGone() {
      throw UsageOfDestroyedObjectException("Usage Of Destroyed Object Exception")
    }
    if cursor >= items.len {
      return (none, false)
    }
    T item = items[cursor]
    cursor += 1
    return (item, true)
  }
}

public class vec<T> : IndexCollection<T> {
  arr<T> items = arr<T>[0]
  uns count = 0

  replace fun uns get_len() { count }

  replace fun bool has(T value) {
    uns i = 0
    while i < count {
      if items[i] == value {
        return true
      }
      i += 1
    }
    return false
  }
  public fun uns get_capacity() { items.len }

  // the counter of open iterators comes from the executeAfter of IndexCollection
  replace fun IndexIterator<T> getIterator() {
    vecIterator<T> iterator = vecIterator<T>(this)
    return ->iterator
  }

  // the growth policy (spec 6.8.2): 16 items first, then the capacity doubles until the block reaches VEC_DOUBLE_LIMIT bytes, then it grows by
  // VEC_GROW_EXTRA thousandths (further-grow-factor). With fixed-grow-step (VEC_GROW_STEP above 0) it grows by that many items each time.
  // The .sizeof of an arr is its header plus the block, so the block is what an empty arr does not have
  fun grow(uns needed) {
    uns newCapacity = 16
    if VEC_GROW_STEP > 0 {
      newCapacity = items.len + VEC_GROW_STEP
    } else if items.len > 0 {
      arr<T> empty
      if items.sizeof - empty.sizeof < VEC_DOUBLE_LIMIT {
        newCapacity = items.len * 2
      } else {
        newCapacity = items.len + items.len * VEC_GROW_EXTRA / 1000
      }
    }
    if newCapacity < needed {
      newCapacity = needed
    }
    resizeStorage(newCapacity)
  }

  fun resizeStorage(uns newCapacity) {
    arr<T> bigger = arr<T>[newCapacity]
    uns i = 0
    while i < count {
      bigger[i] = ->items[i]
      i += 1
    }
    items.trackedMoveTo(bigger)
    items = bigger
  }

  public fun add(->T value) {
    checkUnlocked()
    if count == items.len {
      grow(count + 1)
    }
    items[count] = ->value
    count += 1
  }

  public fun insert(uns index, ->T value) {
    checkUnlocked()
    if index > count {
      throw IndexOutOfRangeException("Index Out Of Range Exception")
    }
    if count == items.len {
      grow(count + 1)
    }
    uns i = count
    while i > index {
      items[i] = ->items[i - 1]
      i -= 1
    }
    items[index] = ->value
    count += 1
  }

  public fun removeAt(uns index) {
    checkUnlocked()
    if index >= count {
      throw IndexOutOfRangeException("Index Out Of Range Exception")
    }
    T gone = ->items[index]
    uns i = index
    while i + 1 < count {
      items[i] = ->items[i + 1]
      i += 1
    }
    count -= 1
  }

  public fun bool remove(T value) {
    uns i = 0
    while i < count {
      if items[i] == value {
        removeAt(i)
        return true
      }
      i += 1
    }
    return false
  }

  public fun uns removeAll(T value) {
    checkUnlocked()
    uns kept = 0
    uns i = 0
    while i < count {
      if items[i] == value {
        T gone = ->items[i]
      } else {
        if kept != i {
          items[kept] = ->items[i]
        }
        kept += 1
      }
      i += 1
    }
    uns removed = count - kept
    count = kept
    return removed
  }

  // every item gets its default value and the size is kept (spec 6.6): the objects held end
  replace fun clear() {
    T none
    uns i = 0
    while i < count {
      items[i] = none
      i += 1
    }
  }

  // room for wanted items in all (spec 6.6): nothing changes when the capacity is already enough
  public fun reserve(uns wanted) {
    checkUnlocked()
    if wanted > items.len {
      resizeStorage(wanted)
    }
  }

  public fun shrinkToFit() {
    checkUnlocked()
    if items.len > count {
      resizeStorage(count)
    }
  }

  public fun fillAtCapacity(T value) {
    checkUnlocked()
    uns i = 0
    while i < items.len {
      items[i] = value
      i += 1
    }
    count = items.len
  }

  public fun resize(uns newLength, T value) {
    checkUnlocked()
    if newLength > items.len {
      resizeStorage(newLength)
    }
    uns i = count
    while i < newLength {
      items[i] = value
      i += 1
    }
    i = newLength
    while i < count {
      T gone = ->items[i]
      i += 1
    }
    count = newLength
  }

  public fun truncate(uns length) {
    checkUnlocked()
    if length < count {
      uns i = length
      while i < count {
        T gone = ->items[i]
        i += 1
      }
      count = length
    }
  }
}

// list<T> (spec 6.8.3): a singly linked list. Every node is allocated on its own and holds the link to the next node and the item; the list keeps the
// count, the first and the last node. The methods check and keep the rules; the node_ calls are the C of the compiler that works on the nodes (CodeGen.List.cs).
public class list<T> : IndexCollection<T> {
  u64 first           // the first node: a pointer to a node in the C (CodeGen.List.cs)
  u64 last            // the last node, only to add at the end
  uns count = 0

  replace fun uns get_len() { count }

  public fun add(->T value) {
    checkUnlocked()
    this.node_append(->value)
  }

  public fun insert(uns index, ->T value) {
    checkUnlocked()
    if index > count {
      throw IndexOutOfRangeException("Index Out Of Range Exception")
    }
    this.node_insert(index, ->value)
  }

  public fun T takeAt(uns index) {
    checkUnlocked()
    if index >= count {
      throw IndexOutOfRangeException("Index Out Of Range Exception")
    }
    return this.node_take(index)
  }

  public fun removeAt(uns index) {
    T gone = takeAt(index)
  }

  public fun uns indexOf(T value) {
    return this.node_indexOf(value)
  }

  replace fun bool has(T value) {
    return this.node_indexOf(value) != UNS_NONE
  }

  public fun bool remove(T value) {
    uns index = indexOf(value)
    if index == UNS_NONE {
      return false
    }
    removeAt(index)
    return true
  }

  public fun uns removeAll(T value) {
    checkUnlocked()
    return this.node_removeAll(value)
  }

  // all the items go, as truncate(0) (spec 6.6): the size changes, so not while the list is iterated
  replace fun clear() {
    checkUnlocked()
    this.node_truncate(0)
  }

  public fun fill(T value) {
    this.node_fill(value)
  }

  public fun fill(uns amount, T value) {
    checkUnlocked()
    this.node_fillCount(amount, value)
  }

  public fun reverse() {
    checkUnlocked()
    this.node_reverse()
  }

  public fun truncate(uns length) {
    checkUnlocked()
    this.node_truncate(length)
  }

  public fun exchange(uns a, uns b) {
    if a >= count || b >= count {
      throw IndexOutOfRangeException("Index Out Of Range Exception")
    }
    this.node_exchange(a, b)
  }

  public fun T replace(uns position, ->T value) {
    if position >= count {
      throw IndexOutOfRangeException("Index Out Of Range Exception")
    }
    return this.node_replace(position, ->value)
  }

  // the counter of open iterators comes from the executeAfter of IndexCollection
  replace fun IndexIterator<T> getIterator() {
    listIterator<T> iterator = listIterator<T>(this)
    return ->iterator
  }

  // the position of value among count items from start, relative to start (the indexOf of a list view)
  asparent fun uns indexOfFrom(uns start, uns amount, T value) {
    return this.node_indexOfFrom(start, amount, value)
  }
}

// the key/value collections (spec 6.7.2); a map passes its values to Collection (has(v) searches the values)
trait MapCollection<Key, Value> : Collection<Value> {
  unrestricted fun bool hasKey(Key key)
  unrestricted fun ->MapIterator<Key, Value> getIterator()
    executeAfter {
      acquireIterator()
    }
}

// .keys and .values of a custom map (spec 6.7.2): views built on getIterator(), children of the map. While a view lives it holds an iterator of
// the map (pin), so the map counts it as open (spec 6.4); a loop over the view asks the map for one more
public class customMapKeys<C, K, V>(C collection as parent) {
  MapIterator<K, V> pin = collection.getIterator()

  public fun uns get_len() { collection.len }
  public fun bool has(K key) { collection.hasKey(key) }
  public fun customMapKeysIterator<K, V> getIterator() {
    return customMapKeysIterator<K, V>(collection.getIterator())
  }
}

public class customMapValues<C, K, V>(C collection as parent) {
  MapIterator<K, V> pin = collection.getIterator()

  public fun uns get_len() { collection.len }
  public fun bool has(V value) { collection.has(value) }
  public fun customMapValuesIterator<K, V> getIterator() {
    return customMapValuesIterator<K, V>(collection.getIterator())
  }
}

// the iterators of the views: one part of each entry of the map's own iterator
public class customMapKeysIterator<K, V>(->MapIterator<K, V> entries) {
  public fun (K value, bool isValid) next() {
    K none
    var entry = entries.next()
    if !entry.isValid {
      return (none, false)
    }
    K part = entry.key
    return (part, true)
  }
}

public class customMapValuesIterator<K, V>(->MapIterator<K, V> entries) {
  public fun (V value, bool isValid) next() {
    V none
    var entry = entries.next()
    if !entry.isValid {
      return (none, false)
    }
    V part = entry.value
    return (part, true)
  }
}

// the key is always read-only; writableNext() gives the value as a writable borrow (spec 6.7): optional, for (k, &v) on a map whose
// iterator does not write it raises at the start of the loop
trait MapIterator<Key, Value> : Iterator {
  public fun (Key key, Value value, bool isValid) next()
  public fun (Key key, &Value value, bool isValid) writableNext() {
    throw MissingWritableIteratorForCustomCollectionException("for (k, &v): the iterator of this map has no writableNext()")
  }
}

// the iterator of a map: a child of its map that keeps a cursor of the tree (spec 6.7, 6.7.2); the cursor is C memory made at
// the first next() and freed by the atEnd (CodeGen.Sets.cs). writableNext() waits for borrows inside tuples
public class mapIterator<K, V>(map<K, V> collection as parent) : MapIterator<K, V> {
  u64 cursor

  replace fun (K key, V value, bool isValid) next() {
    K noKey
    V noValue
    if !this.cur_more() {
      return (noKey, noValue, false)
    }
    K key = this.cur_value()
    V value = this.cur_entry()
    this.cur_advance()
    return (key, value, true)
  }
} atEnd {
  this.cur_close()
  if collection != null {
    collection.releaseIterator()
  }
}


// the items of a set are read-only: no writableNext() (spec 6.7.3)
trait SetIterator<Item> : Iterator {
  public fun (Item value, bool isValid) next()
}

trait SetCollection<Item> : Collection<Item> {
  public fun SetIterator<Item> getIterator()
    executeAfter {
      acquireIterator()
    }
}

// the iterator of a set: a child of its set that keeps a cursor of the tree (spec 6.7.3, 6.8.4.1); the cursor is C memory made at the first next()
// and freed by the atEnd (CodeGen.Sets.cs)
public class setIterator<T>(set<T> collection as parent) : SetIterator<T> {
  u64 cursor

  replace fun (T value, bool isValid) next() {
    T none
    if !this.cur_more() {
      return (none, false)
    }
    T item = this.cur_value()
    this.cur_advance()
    return (item, true)
  }
} atEnd {
  this.cur_close()
  if collection != null {
    collection.releaseIterator()
  }
}

// map<K, V> (spec 6.8.4): sorted by key, a B+ tree (spec 6.8.4.1). The methods check the rules (the counter of open iterators) and call the tree_
// members, which are C emitted by the compiler (CodeGen.Map.cs). c[k] and c[k] = v are C at the call site too
public class map<K, V> : MapCollection<K, V> {
  u64 tree              // the tree: a df_bt in the C (CodeGen.Map.cs)

  replace fun uns get_len() { this.tree_len() }

  // the clone (spec 12.6): a new map<K, V> with the entries copied (the same as add(this) into an empty one)
  public fun map<K, V> clone() {
    map<K, V> copy = []
    copy.add(this)
    return ->copy
  }

  replace fun bool has(V value) {
    return this.tree_hasValue(value)
  }

  // the counter of open iterators comes from the executeAfter of MapCollection
  replace fun ->MapIterator<K, V> getIterator() {
    mapIterator<K, V> iterator = mapIterator<K, V>(this)
    return ->iterator
  }

  replace fun bool hasKey(K key) {
    return this.tree_hasKey(key)
  }

  // adds the pair, or replaces the value of an existing key: false when it replaced (spec 6.6)
  public fun bool add(->K key, ->V value) {
    if this.tree_hasKey(key) {
      this.tree_set(->key, ->value)
      return false
    }
    checkUnlocked()
    this.tree_set(->key, ->value)
    return true
  }

  // merges another map of the same kind: the new value wins (spec 6.6); the entries are copied, other is unchanged
  public fun add(map<K, V> other) {
    for (K key, V value) in other {
      if !this.tree_hasKey(key) {
        checkUnlocked()
      }
      this.tree_setCopy(key, value)
    }
  }

  // found, and the value (spec 6.6): an object is lent, read-only (Dog d) or read/write (&Dog d) as the caller declares it; a missing key
  // gives false and the zero value (null for an object), or otherwise
  public fun bool, V tryGet(K key) {
    if !this.tree_hasKey(key) {
      return false, this.tree_none()
    }
    return true, this.tree_get(key)
  }

  public fun bool, V tryGet(K key, V otherwise) {
    if !this.tree_hasKey(key) {
      return false, otherwise
    }
    return true, this.tree_get(key)
  }

  // the value of key leaves the map with its entry (->m[k], spec 6.6); a missing key gives the zero value
  public fun ->V takeAt(K key) {
    checkUnlocked()
    return this.tree_take(key)
  }

  public fun removeAt(K key) {
    checkUnlocked()
    this.tree_remove(key)
  }

  // the values of two keys exchanged (spec 6.6); when only one key exists its value moves to the other, which is added, and the first
  // entry goes; when neither exists nothing happens. Only that case adds and removes an entry: it is checked against open iterators
  public fun swap(K key1, K key2) {
    if this.tree_hasKey(key1) != this.tree_hasKey(key2) {
      checkUnlocked()
    }
    this.tree_swap(key1, key2)
  }

  // the first entry in key order that holds the value
  public fun bool remove(V value) {
    checkUnlocked()
    return this.tree_removeValue(value)
  }

  public fun uns removeAll(V value) {
    checkUnlocked()
    return this.tree_removeAllValues(value)
  }

  public fun K keyOf(V value) {
    return this.tree_keyOf(value)
  }

  // all the entries go (spec 6.6): the size changes, so not while the map is iterated
  replace fun clear() {
    checkUnlocked()
    this.tree_clear()
  }

  // .keys and .values (spec 6.6): views that count as open while they exist (spec 6.4)
  public fun mapKeys<K, V> get_keys() {
    acquireIterator()
    mapKeys<K, V> view = mapKeys<K, V>(this)
    return ->view
  }

  public fun mapValues<K, V> get_values() {
    acquireIterator()
    mapValues<K, V> view = mapValues<K, V>(this)
    return ->view
  }

  // what the views ask their map (they hold a read-only reference to it)
  asparent fun uns viewLen() {
    return this.tree_len()
  }

  asparent fun bool viewHasKey(K key) {
    return this.tree_hasKey(key)
  }

  asparent fun bool viewHasValue(V value) {
    return this.tree_hasValue(value)
  }
}

// the keys and the values of a map (spec 6.5, 6.6): read-only views, children of their map, counted as open while they exist (spec 6.4).
// for x in m.keys, m.keys.len, m.keys.has(x), m.keys! and printing are C over the map itself (CodeGen.Map.cs), with no view object
public class mapKeys<K, V>(map<K, V> collection as parent) {
  public fun uns get_len() {
    return collection.viewLen()
  }

  public fun bool has(K key) {
    return collection.viewHasKey(key)
  }
} atEnd {
  if collection != null {
    collection.releaseIterator()
  }
}

public class mapValues<K, V>(map<K, V> collection as parent) {
  public fun uns get_len() {
    return collection.viewLen()
  }

  public fun bool has(V value) {
    return collection.viewHasValue(value)
  }
} atEnd {
  if collection != null {
    collection.releaseIterator()
  }
}

// set<T> (spec 6.8.6), alias bset: sorted, the B+ tree of map with an empty value (spec 6.8.4.1); the tree_ members are C emitted by the compiler
// (CodeGen.Sets.cs)
public class set<T> : SetCollection<T> {
  u64 tree              // the tree: a df_bt in the C, values of 0 bytes

  replace fun uns get_len() { this.tree_len() }

  // the clone (spec 12.6): a new set<T> with the entries copied (the same as add(this) into an empty one)
  public fun set<T> clone() {
    set<T> copy = []
    copy.add(this)
    return ->copy
  }

  replace fun bool has(T item) {
    return this.tree_has(item)
  }

  // the counter of open iterators comes from the executeAfter of SetCollection
  replace fun SetIterator<T> getIterator() {
    setIterator<T> iterator = setIterator<T>(this)
    return ->iterator
  }

  // true when the item is new; an item already there is left as it is (spec 6.6)
  public fun bool add(->T item) {
    if this.tree_has(item) {
      return false
    }
    checkUnlocked()
    this.tree_add(->item)
    return true
  }

  // adds the items of another collection with the same item type, set and hset mixed: the number actually added (spec 6.6)
  public fun uns add(arr<T> other) {
    uns added = 0
    for T item in other {
      if add(item) {
        added += 1
      }
    }
    return added
  }

  public fun uns add(vec<T> other) {
    uns added = 0
    for T item in other {
      if add(item) {
        added += 1
      }
    }
    return added
  }

  public fun uns add(list<T> other) {
    uns added = 0
    for T item in other {
      if add(item) {
        added += 1
      }
    }
    return added
  }

  public fun uns add(set<T> other) {
    uns added = 0
    for T item in other {
      if add(item) {
        added += 1
      }
    }
    return added
  }

  public fun uns add(hset<T> other) {
    uns added = 0
    for T item in other {
      if add(item) {
        added += 1
      }
    }
    return added
  }
  public fun bool remove(T item) {
    checkUnlocked()
    return this.tree_remove(item)
  }

  // the new sets (spec 6.8.6): a set of the kind of this one; other can be a set or an hset. The items are copied, both sets are unchanged
  public fun set<T> union(set<T> other) {
    set<T> result = []
    for T item in this {
      result.add(item)
    }
    for T item in other {
      result.add(item)
    }
    return ->result
  }

  public fun set<T> intersection(set<T> other) {
    set<T> result = []
    for T item in this {
      if other.has(item) {
        result.add(item)
      }
    }
    return ->result
  }

  public fun set<T> difference(set<T> other) {
    set<T> result = []
    for T item in this {
      if !other.has(item) {
        result.add(item)
      }
    }
    return ->result
  }

  public fun set<T> symmetricDifference(set<T> other) {
    set<T> result = []
    for T item in this {
      if !other.has(item) {
        result.add(item)
      }
    }
    for T item in other {
      if !this.has(item) {
        result.add(item)
      }
    }
    return ->result
  }

  public fun set<T> union(hset<T> other) {
    set<T> result = []
    for T item in this {
      result.add(item)
    }
    for T item in other {
      result.add(item)
    }
    return ->result
  }

  public fun set<T> intersection(hset<T> other) {
    set<T> result = []
    for T item in this {
      if other.has(item) {
        result.add(item)
      }
    }
    return ->result
  }

  public fun set<T> difference(hset<T> other) {
    set<T> result = []
    for T item in this {
      if !other.has(item) {
        result.add(item)
      }
    }
    return ->result
  }

  public fun set<T> symmetricDifference(hset<T> other) {
    set<T> result = []
    for T item in this {
      if !other.has(item) {
        result.add(item)
      }
    }
    for T item in other {
      if !this.has(item) {
        result.add(item)
      }
    }
    return ->result
  }

  // the tests (spec 6.8.6): every item of this set is in other; every item of other is in this set; no item in common
  public fun bool isSubsetOf(set<T> other) {
    for T item in this {
      if !other.has(item) {
        return false
      }
    }
    return true
  }

  public fun bool isSupersetOf(set<T> other) {
    for T item in other {
      if !this.has(item) {
        return false
      }
    }
    return true
  }

  public fun bool isDisjointFrom(set<T> other) {
    for T item in this {
      if other.has(item) {
        return false
      }
    }
    return true
  }

  public fun bool isSubsetOf(hset<T> other) {
    for T item in this {
      if !other.has(item) {
        return false
      }
    }
    return true
  }

  public fun bool isSupersetOf(hset<T> other) {
    for T item in other {
      if !this.has(item) {
        return false
      }
    }
    return true
  }

  public fun bool isDisjointFrom(hset<T> other) {
    for T item in this {
      if other.has(item) {
        return false
      }
    }
    return true
  }

  // the item leaves the set (->s[item], spec 6.6); a missing item gives the zero value
  public fun T takeAt(T item) {
    checkUnlocked()
    return this.tree_take(item)
  }

  replace fun clear() {
    checkUnlocked()
    this.tree_clear()
  }
}
""";

  // the vec copy a type name stands for (the name of the instance of the generic class vec), or false
  bool IsVec(string type) => vecPrelude && classInstanceArgs.TryGetValue(type, out var instance) && instance.Template.Name == "vec";

  string VecElem(string type) => classInstanceArgs[type].Args[0];

  string VecField(string type, string name) => FieldCandidates(ObjInfo(type), name, true).First().CName;

  string VecArrType(string vecType) => "arr<" + VecElem(vecType) + ">";

  // the live items as an array value (pointer and count): the arrays' own code works on it
  Expr VecView(Expr vec) {
    string arrType = VecArrType(vec.Type);
    string held = NewTemp();
    string code = $"({{ {CType(vec.Type)} {held} = {NullChecked(vec.Code, vec.Type)}; ({CType(arrType)}){{ {held}->{VecField(vec.Type, "items")}.p, {held}->{VecField(vec.Type, "count")} }}; }})";
    return new Expr(code, arrType);
  }

  // C function that prints a vec as [a, b, c] (null for a null vec)
  string VecStrFunction(string vecType, Node at) {
    string name = "df_vec_str_" + System.Text.RegularExpressions.Regex.Replace(vecType, @"[^A-Za-z0-9_]", "_");
    if (arrayHelpers.Add(name)) {
      string elem = VecElem(vecType);
      string arrName = ArrStrFunction(elem, at);
      arrayCode.Append($"static df_string {name}({CType(vecType)} v) {{\n");
      arrayCode.Append("  if (v == NULL) {\n    return df_str_lit(\"null\", 4);\n  }\n");
      arrayCode.Append($"  {ArrCType(elem)} a = {{ v->{VecField(vecType, "items")}.p, v->{VecField(vecType, "count")} }};\n");
      arrayCode.Append($"  return {arrName}(a);\n}}\n\n");
    }
    return name;
  }

  // v[i]
  Expr VecIndex(Expr obj, Expr index, Node n) {
    string elem = VecElem(obj.Type);
    string items = VecField(obj.Type, "items");
    string count = VecField(obj.Type, "count");
    string code = WithTemp(new Expr(NullChecked(obj.Code, obj.Type), obj.Type), vec => WithTemp(new Expr(IndexValue(index, n), NativeUns), position =>
      CheckRaise($"(df_idx_ok({vec}->{count}, {position}, {fn!.NameConst}) ? {vec}->{items}.p[{position}] : {ZeroValue(elem)})", elem)));
    return new Expr(code, elem);
  }

  // the constructor call of a copy of vec: an empty vector
  string VecNewEmpty(string vecType) {
    var ctor = funs[vecType][0];
    return UserCallCode(ctor, $"{ctor.CName}()");
  }

  // vec<T>[capacity]: empty, with room for that many items
  Expr VecNewWithCapacity(Node generic, Node sizeNode, Scope scope) {
    if (generic.Children.Count != 2) {
      throw Error("vec needs one element type: vec<T>[capacity]", generic);
    }
    string type = ResolveType(Synthetic("Type", generic, "vec").Add(generic.Children[1]));
    string elem = VecElem(type);
    var size = ExprOf(sizeNode, scope, "u64");
    string held = NewTemp();
    string count = NewTemp();
    string code = $"({{ df_uns {count} = {IndexValue(size, sizeNode)}; {CType(type)} {held} = {VecNewEmpty(type)}; "
      + $"free({held}->{VecField(type, "items")}.p); {held}->{VecField(type, "items")} = ({ArrCType(elem)}){{ ({CType(elem)}*)df_calloc({count}, sizeof({CType(elem)})), {count} }}; {held}; }})";
    return new Expr(code, type, true);
  }

  // [a, b, c] assigned to a vec
  Expr VecLiteral(Node list, Scope scope, string type) {
    string elem = VecElem(type);
    string held = NewTemp();
    int count = list.Children.Count;
    var sb = new StringBuilder();
    sb.Append($"({{ {CType(type)} {held} = {VecNewEmpty(type)}; ");
    if (count > 0) {
      sb.Append($"free({held}->{VecField(type, "items")}.p); {held}->{VecField(type, "items")} = ({ArrCType(elem)}){{ ({CType(elem)}*)df_calloc({count}, sizeof({CType(elem)})), {count} }}; ");
    }
    for (int index = 0; index < count; index++) {
      var item = list.Children[index];
      if (BoxInner(elem) != null) {
        item = BoxCall(item, elem);   // [first, Dog("x")] of a vec<@Dog> (spec 12.7)
      }
      var value = ArrItemValue(item, Adopted(ExprOf(item, scope, elem), item), elem, item);
      if (IsClass(elem) && !value.Fresh && value.Type != "null") {
        throw Error("a vec owns its items: put a new object in the literal, or move one in with ->x", item);
      }
      sb.Append($"{held}->{VecField(type, "items")}.p[{index}] = {StrItemAs(value, elem, Convert(value, elem, item), item)}; ");
    }
    sb.Append($"{held}->{VecField(type, "count")} = {count}; {held}; }})");
    return new Expr(sb.ToString(), type, true);
  }

  // the type of a bare 'vec' declared with a literal: vec values = [1, 2, 3]
  string InferVecType(Node list, Scope scope, Node at) {
    if (list.Children.Count == 0) {
      throw Error("an empty literal needs a declared type: vec<T>", list);
    }
    var values = list.Children.Select(item => ExprOf(item, scope)).ToList();
    return ClassInstanceName(genericClasses["vec"], new List<string> { CommonType(values, list) }, at);
  }

  // arr.getIterator(): an object that implements IndexIterator<T> and holds a cursor
  Expr ArrayIterator(Expr array, Node at) {
    if (!vecPrelude) {
      throw Error("the iterator of an array is not available here", at);
    }
    string name = ClassInstanceName(genericClasses["arrIterator"], new List<string> { ArrElem(array.Type) }, at);
    var ctor = funs[name][0];
    // the iterator opens its array in the side table of open iterators; its atEnd closes it (spec 6.4)
    NeedChunk("arriter");
    string held = NewTemp();
    return new Expr($"({{ {CType(array.Type)} {held} = {array.Code}; df_ait_open({held}.p); {UserCallCode(ctor, $"{ctor.CName}({held})")}; }})", name, true);
  }

  // a class of the program that implements IndexCollection<T>, SetCollection<T> or MapCollection<K, V>: for x in c asks getIterator() once and
  // calls next() until isValid is false (spec 6.7, 6.9). The items of a map are its (key, value) entries
  string? CustomCollectionElem(string type) {
    if (CustomMapTypes(type) is (string key, string value)) {
      return MakeTuple(new[] { (key, (string?)"key"), (value, (string?)"value") });
    }
    if (vecPrelude && classInstanceArgs.TryGetValue(type, out var view) && view.Template.Name is "customMapKeys" or "customMapValues") {
      return view.Template.Name == "customMapKeys" ? view.Args[1] : view.Args[2];   // for k in m.keys, for v in m.values on a custom map
    }
    if (!vecPrelude || !classes.TryGetValue(type, out var cls) || IsVec(type) || IsSet(type)) {
      return null;
    }
    foreach (var trait in AllTraits(cls)) {
      if (classInstanceArgs.TryGetValue(trait.Name, out var copy) && copy.Template.Name is "IndexCollection" or "SetCollection") {
        return copy.Args[0];
      }
    }
    return null;
  }

  // a class of the program that implements IndexCollection<T> (spec 6.7.1, 6.9): its item type. c[k], c[k] = v and c[a..b] call its
  // read_pos, set_pos and get_view (spec 6.7)
  string? CustomIndexElem(string type) {
    if (!vecPrelude || !classes.TryGetValue(type, out var cls) || IsVec(type) || IsList(type) || IsView(type)) {
      return null;
    }
    foreach (var trait in AllTraits(cls)) {
      if (classInstanceArgs.TryGetValue(trait.Name, out var copy) && copy.Template.Name == "IndexCollection") {
        return copy.Args[0];
      }
    }
    return null;
  }

  Expr CustomIndexCall(Expr collection, string name, List<Node> args, Scope scope, Node at, string written) {
    string missing = $"{DisplayName(collection.Type)} has no {name}: a custom collection writes {written} for this operator (spec 6.7, 6.9)";
    try {
      return ObjectCall(collection, name, args, scope, at) ?? throw Error(missing, at);
    } catch (CompileException e) when (e.Message.Contains($"has no function '{name}'")) {
      throw Error(missing, at);
    }
  }

  // a class of the program that implements MapCollection<K, V> (spec 6.7.2): its key and value types
  (string Key, string Value)? CustomMapTypes(string type) {
    if (!vecPrelude || !classes.TryGetValue(type, out var cls) || IsMap(type) || IsSet(type)) {
      return null;
    }
    foreach (var trait in AllTraits(cls)) {
      if (classInstanceArgs.TryGetValue(trait.Name, out var copy) && copy.Template.Name == "MapCollection") {
        return (copy.Args[0], copy.Args[1]);
      }
    }
    return null;
  }

  // c[k], c[k] = v and ->c[k] on a custom map: its read_key, set_key and move_out (spec 6.7)
  Expr CustomMapCall(Expr map, string name, List<Node> args, Scope scope, Node at) =>
    ObjectCall(map, name, args, scope, at) ?? throw Error($"a custom map writes {name} (spec 6.7.2)", at);

  // ->v[i]: the item goes to the receiver and the slot is zeroed (spec 6.6); a basic value is copied
  Expr GiftIndex(Node gift, Node operand, Scope scope) {
    if (operand.Children.Count > 1 && operand.Children[1].Kind == "Range") {
      var view = IndexExpr(operand, scope);   // ->c[a..b]: the view is new, the receiver owns it (spec 6.5)
      return new Expr(view.Code, view.Type, true);
    }
    if (!countedItemGift && CountedItemRef(operand, scope) is CountedRefInfo counted) {
      throw PlainGiftOfCounted(counted, operand, gift);   // a counted receiver takes it through TakeItemUsage (spec 12.7)
    }
    if (operand.Children[0].Kind != "Index" && IsView(ExprOf(operand.Children[0], scope).Type)) {
      throw Error("a view is read-only: its items cannot be moved out (spec 6.5)", gift);
    }
    if (ReadOnlyVariable(operand.Children[0], scope) is not null) {
      throw Error($"'{operand.Children[0].Text}' is a read-only reference: its items cannot be moved out", gift);
    }
    var obj = ExprOf(operand.Children[0], scope);
    if (CustomMapTypes(obj.Type) != null) {
      var movedOut = CustomMapCall(obj, "move_out", new List<Node> { operand.Children[1] }, scope, gift);   // spec 6.7
      return new Expr(movedOut.Code, movedOut.Type, true);
    }
    if (IsMap(obj.Type) || IsSet(obj.Type)) {
      // the value leaves the map with its entry, the key ends; the item leaves a set (spec 6.6)
      var mapValue = ObjectCall(obj, "takeAt", new List<Node> { operand.Children[1] }, scope, gift) ?? throw Error("no takeAt", gift);
      return new Expr(mapValue.Code, mapValue.Type, mapValue.Fresh || IsStrItem(mapValue.Type));
    }
    if (IsList(obj.Type)) {
      // the item leaves the list and the node goes away (spec 6.6)
      var removed = ObjectCall(obj, "takeAt", new List<Node> { operand.Children[1] }, scope, gift) ?? throw Error("no takeAt", gift);
      return new Expr(removed.Code, removed.Type, IsClass(removed.Type) || IsStrItem(removed.Type));
    }
    bool isVec = IsVec(obj.Type);
    if (!isVec && !IsArr(obj.Type)) {
      throw Error("only a variable, a field or an item of an array or a vector can be moved with ->", gift);
    }
    string elem = isVec ? VecElem(obj.Type) : ArrElem(obj.Type);
    if (IsArr(elem)) {
      return ArrGiftIndex(obj, isVec, operand, scope, gift);   // the array leaves the slot, the slot is empty (spec 6.8.1)
    }
    if (!IsClass(elem) && !IsStrItem(elem) && !ItemOwnsParts(elem)) {   // a tuple or struct item leaves its slot empty, also in the library (spec 3.2)
      if (GiftWarningApplies()) {
        Warn("-> on a basic value is ignored: it is a copy", gift, 1);
      }
      return IndexExpr(operand, scope);
    }
    var index = ExprOf(operand.Children[1], scope, "u64");
    string holder = NewTemp();
    string position = NewTemp();
    string taken = NewTemp();
    string items = isVec ? $"{holder}->{VecField(obj.Type, "items")}" : holder;
    string length = isVec ? $"{holder}->{VecField(obj.Type, "count")}" : $"{holder}.len";
    string source = isVec ? NullChecked(obj.Code, obj.Type) : obj.Code;
    string code = CheckRaise($"({{ {CType(obj.Type)} {holder} = {source}; df_uns {position} = {IndexValue(index, gift)}; "
      + $"{CType(elem)} {taken} = {ZeroValue(elem)}; if (df_idx_ok({length}, {position}, {fn!.NameConst})) {{ {taken} = {items}.p[{position}]; {items}.p[{position}] = {ZeroValue(elem)}; }} {taken}; }})", elem);
    return new Expr(code, elem, true);
  }

  // the end of a vec: the items it owns end, then its block of memory is freed
  void EmitVecDropGlue(StringBuilder sb, ClassInfo cls) {
    string items = VecField(cls.Name, "items");
    string count = VecField(cls.Name, "count");
    if (IsClass(VecElem(cls.Name))) {
      sb.Append($"  for (df_uns i = 0; i < self->{count}; i++) {{ if (self->{items}.p[i] != NULL) {{ void* o = (void*)self->{items}.p[i]; self->{items}.p[i] = NULL; df_drop(o); }} }}\n");
    }
    if (VecElem(cls.Name) == "string") {
      sb.Append($"  for (df_uns i = 0; i < self->{items}.len; i++) {{ df_str_free(self->{items}.p[i]); self->{items}.p[i] = NULL; }}\n");
    }
    if (VecElem(cls.Name) == "string?") {
      sb.Append($"  for (df_uns i = 0; i < self->{items}.len; i++) {{ df_opt_str_drop(&self->{items}.p[i]); }}\n");   // spec 7.1
    }
    if (IsFunType(VecElem(cls.Name))) {
      sb.Append($"  for (df_uns i = 0; i < self->{items}.len; i++) {{ df_fn_drop(&self->{items}.p[i]); }}\n");   // spec 13.3.5
    }
    if (IsArr(VecElem(cls.Name))) {
      // spec 6.8.1
      sb.Append($"  for (df_uns i = 0; i < self->{items}.len; i++) {{ {ArrDropHelper(VecElem(cls.Name))}(self->{items}.p[i]); self->{items}.p[i] = {ZeroValue(VecElem(cls.Name))}; }}\n");
    }
    if (ItemOwnsParts(VecElem(cls.Name))) {
      // spec 3.2
      sb.Append($"  for (df_uns i = 0; i < self->{count}; i++) {{ {TupleItemDropHelper(VecElem(cls.Name))}(self->{items}.p[i]); }}\n");
    }
    if (TrackHooks) {
      sb.Append($"  {TrackedBlockEnd($"self->{items}.p", $"self->{items}.len * sizeof(*self->{items}.p)")}\n");   // tracked pointers into it (spec 12.1)
    }
    sb.Append($"  free(self->{items}.p);\n  self->{items}.p = NULL;\n  self->{items}.len = 0;\n  self->{count} = 0;\n");
  }

  // v.pop(&x): the last item moves into x (the old value of x ends); false and the default value when the vector is empty (spec 6.6)
  Expr VecPop(Expr vec, List<Node> args, Scope scope, Node at) {
    if (args.Count == 1 && IsBarePlace(args[0])) {
      args[0] = Synthetic("WritableAddressOf", args[0]).Add(args[0]);   // pop(x): the item is written into x (spec 6.6, 13.1)
    }
    if (args.Count != 1 || args[0].Kind != "WritableAddressOf") {
      throw Error("pop takes one writable variable: pop(x)", at);
    }
    var targetNode = args[0].Children[0];
    if (BoxInner(VecElem(vec.Type)) != null) {
      return CountedVecPop(vec, targetNode, scope, at);
    }
    var target = LValue(targetNode, scope);
    if (target.IsConst) {
      throw Error($"'{targetNode.Text}' is const", at);
    }
    string elem = VecElem(vec.Type);
    if (target.Type != elem && !Assignable(target.Type, elem)) {
      throw Error($"pop gives {elem}, but '{targetNode.Text}' is {target.Type}", at);
    }
    MarkAssigned(target.Variable);
    string items = VecField(vec.Type, "items");
    string count = VecField(vec.Type, "count");
    string held = NewTemp();
    string ok = NewTemp();
    string incoming = NewTemp();
    string old = NewTemp();
    bool owned = IsClass(target.Type) && (target.Variable?.Own ?? target.IsField);
    bool ownsArray = IsArr(target.Type) && !LibraryCode && (target.Variable is { OwnsArray: true } or { RefSlot: true } || target.IsField || target.IsStatic);
    string zero = ZeroValue(elem);
    string store = Convert(new Expr(incoming, elem), target.Type, at);
    string assignCode = target.Type == "string?" && elem == "string?"
      ? $"df_opt_str_set(&{target.Code}, {incoming}); "   // the item moves into the variable or the field, the old string ends
      : target.Type == "string"
      ? StrAssign(target, "true", elem == "string?" ? incoming + ".val" : incoming) + "; "   // the item moves into the variable or the field, the old string ends
      : $"{CType(target.Type)} {old} = {target.Code}; {target.Code} = {store}; " + (owned ? $"if ({old} != {target.Code}) {{ df_drop((void*){old}); }} " : "")
        + (ownsArray && target.Variable?.ArrFlag is string flag
          ? $"if ({flag} && {old}.p != {target.Code}.p) {{ {ArrDropHelper(target.Type)}({old}); }} {flag} = true; "   // a mixed local: its own old array ends, it owns the new one
          : ownsArray ? $"if ({old}.p != {target.Code}.p) {{ {ArrDropHelper(target.Type)}({old}); }} " : "")   // the old array of an owner ends (spec 6.8.1)
        + (IsTupleOwner(target) ? OwnedTupleDrop(target.Type, old) : "");   // the old parts of a tuple owner end (spec 3.2)
    string code = $"({{ {CType(vec.Type)} {held} = {NullChecked(vec.Code, vec.Type)}; bool {ok} = false; {CType(elem)} {incoming} = {zero}; {LockCheck(held, vec.Type)}"
      + $"if ({held}->{count} > 0) {{ {held}->{count} -= 1; {incoming} = {held}->{items}.p[{held}->{count}]; {held}->{items}.p[{held}->{count}] = {zero}; {ok} = true; }} "
      + assignCode
      + $"{ok}; }})";
    return new Expr(owned ? CheckRaise(code, "bool") : code, "bool");
  }

  // members of a vec that the arrays already have: they work on the live items
  static readonly HashSet<string> VecArrayMembers = new() { "has", "indexOf", "fill", "reverse", "sort", "sortUnstable", "swap", "replace" };

  // the ones that reorder the items cannot run while the vec has open iterators (spec 6.4); fill(value) and swap can
  static readonly HashSet<string> VecChangingMembers = new() { "reverse", "sort", "sortUnstable" };

  // the block size up to which a vec doubles its capacity (double-grow-limit, default 4mb), and what it adds above it, in thousandths of the
  // capacity (further-grow-factor 1.5: 500) (spec 6.8.2, Compiler_Options.md)
  static long VecDoubleGrowLimit = 4 * 1024 * 1024;
  static int VecGrowExtra = 500;
  static long VecGrowStep;   // fixed-grow-step: a vec grows by this many items (0: the doubling above)

  // room for at least needed items (the C of grow in VecPrelude: 16 items first, double up to VecDoubleGrowLimit bytes, then by half, at least what is
  // needed; with fixed-grow-step the step each time); the new slots are zero
  string VecReserve(string held, string type, string needed) {
    string elemType = CType(VecElem(type));
    string items = $"{held}->{VecField(type, "items")}";
    string want = NewTemp();
    string capacity = NewTemp();
    string bigger = NewTemp();
    string grown = VecGrowStep > 0 ? $"{items}.len + {VecGrowStep}"   // fixed-grow-step
      : $"{items}.len == 0 ? 16 : {items}.len * sizeof({elemType}) < {VecDoubleGrowLimit} ? {items}.len * 2 : {items}.len + {items}.len * {VecGrowExtra} / 1000";
    return $"df_uns {want} = {needed}; if ({want} > (df_uns)SIZE_MAX / sizeof({elemType})) {{ df_out_of_memory(); }} if ({want} > {items}.len) {{ df_uns {capacity} = {grown}; "
      + $"if ({capacity} < {want}) {{ {capacity} = {want}; }} "
      + $"{elemType}* {bigger} = ({elemType}*)df_calloc({capacity}, sizeof({elemType})); if ({held}->{VecField(type, "count")} > 0) {{ memcpy({bigger}, {items}.p, {held}->{VecField(type, "count")} * sizeof({elemType})); }} "
      + $"free({items}.p); {items}.p = {bigger}; {items}.len = {capacity}; }} ";
  }

  // the members of a vec written in C here: add(collection), removeAt(range), copyFrom (spec 6.6)
  Expr? VecMember(Expr vec, string name, List<Node> args, Scope scope, Node at) {
    string elem = VecElem(vec.Type);
    CheckCountedItemsMember(ObjInfo(vec.Type), name, at);   // fill, sort, has ... would hand out or compare the boxes (spec 12.7)
    if (name == "add" && args.Count == 1 && AddedCollectionType(args[0], scope, elem) is string sourceType) {
      return VecAddCollection(vec, args[0], sourceType, scope, at);
    }
    if (name == "removeAt" && args.Count == 1 && args[0].Kind == "Range") {
      return VecRemoveRange(vec, args[0], scope);
    }
    if (name == "copyFrom") {
      return CollectionCopyFrom(vec, args, scope, at);
    }
    return null;
  }

  // vec.add(other) copies the items of an index collection at the end; vec.add(->other) moves them, and the collection given ends (spec 6.6)
  Expr VecAddCollection(Expr vec, Node arg, string sourceType, Scope scope, Node at) {
    string elem = VecElem(vec.Type);
    bool moving = arg.Kind == "Gift";
    bool cloning = (IsClass(elem) || IsArr(elem) || ItemOwnsParts(elem)) && !moving;   // a plain add(other) clones the object items (spec 6.6, 12.6) and the arrays (6.8.1)
    cloneUsed |= cloning;
    var source = ExprOf(arg, scope, sourceType);   // a literal takes the type of the source (point 53)
    string held = NewTemp();
    string s = NewTemp();
    string amount = NewTemp();
    bool sourceIsObject = !IsArr(sourceType);
    string items = $"{held}->{VecField(vec.Type, "items")}";
    string count = $"{held}->{VecField(vec.Type, "count")}";
    var sb = new StringBuilder();
    sb.Append($"({{ {CType(vec.Type)} {held} = {NullChecked(vec.Code, vec.Type)}; {CType(sourceType)} {s} = {(sourceIsObject ? NullChecked(source.Code, sourceType) : source.Code)}; ");
    if (sourceType == vec.Type) {
      sb.Append($"if ({s} == {held}) {{ df_raise(&df_desc_ModifyingProtectedSourceException, {fn!.NameConst}); {RaiseJump} }} ");
    }
    sb.Append(LockCheck(held, vec.Type));
    sb.Append($"df_uns {amount} = {SourceLength(sourceType, s)}; {VecReserve(held, vec.Type, $"{count} + {amount}")}");
    sb.Append(ForEachSourceItem(sourceType, s, "0", amount, item =>
      $"{items}.p[{count}] = {(cloning ? (ItemOwnsParts(elem) ? $"{TupleItemDupHelper(elem, at)}({item})" : CloneValue(item, elem, at)) : IsStrItem(elem) && !moving ? StrItemDup(elem, item) : item)}; {count} += 1; " + (moving && (IsClass(elem) || elem == "string") ? $"{item} = NULL; " : moving && (IsArr(elem) || elem == "string?" || IsFunType(elem)) ? $"{item} = {ZeroValue(elem)}; " : "")));
    if (moving && sourceIsObject) {
      sb.Append($"df_drop((void*){s}); ");   // the collection was moved in: its items are gone and it ends
    }
    sb.Append("})");
    return new Expr(sb.ToString(), "void");
  }

  // vec.removeAt(a..b), a..=b, ..b, a..: the items of the range end, the ones after it move down (spec 6.6)
  Expr VecRemoveRange(Expr vec, Node range, Scope scope) {
    string elem = VecElem(vec.Type);
    string held = NewTemp();
    string start = NewTemp();
    string end = NewTemp();
    string step = NewTemp();
    string items = $"{held}->{VecField(vec.Type, "items")}";
    string count = $"{held}->{VecField(vec.Type, "count")}";
    string outside = $"{{ df_raise(&df_desc_IndexOutOfRangeException, {fn!.NameConst}); {RaiseJump} }}";
    var sb = new StringBuilder();
    sb.Append($"({{ {CType(vec.Type)} {held} = {NullChecked(vec.Code, vec.Type)}; ");
    sb.Append($"df_uns {start} = {(range.Children[0].Kind == "Open" ? "0" : IndexArgument(range.Children[0], scope))}; ");
    if (range.Children[1].Kind == "Open") {
      sb.Append($"df_uns {end} = {count}; ");
    } else if (range.Text == "..=") {
      sb.Append($"df_uns {end} = {IndexArgument(range.Children[1], scope)}; if ({end} == DF_UNS_MAX) {outside} {end} += 1; ");
    } else {
      sb.Append($"df_uns {end} = {IndexArgument(range.Children[1], scope)}; ");
    }
    sb.Append($"if ({start} > {end} || {end} > {count}) {outside} ");
    sb.Append(LockCheck(held, vec.Type));
    sb.Append($"for (df_uns {step} = {start}; {step} < {end}; {step}++) {{ {DropListItem(elem, $"{items}.p[{step}]")}}} ");
    sb.Append($"if ({end} < {count}) {{ memmove({items}.p + {start}, {items}.p + {end}, ({count} - {end}) * sizeof(*{items}.p)); }} ");
    sb.Append($"for (df_uns {step} = {count} - ({end} - {start}); {step} < {count}; {step}++) {{ {items}.p[{step}] = {ZeroValue(elem)}; }} ");
    sb.Append($"{count} -= {end} - {start}; }})");
    return new Expr(sb.ToString(), "void");
  }

  // a change of the size or of the order while the collection has open iterators or views (spec 6.4): ModifyingIteratedCollectionException
  string LockCheck(string held, string type) =>
    $"if ({held}->{VecField(type, "iteratorCounter")} > 0) {{ df_raise(&df_desc_ModifyingIteratedCollectionException, {fn!.NameConst}); {RaiseJump} }} ";

  Expr? VecArrayMember(Expr vec, string name, List<Node> args, Scope scope, Node at) {
    if (!VecChangingMembers.Contains(name)) {
      return ArrayMethod(VecView(vec), name, args, scope, at);
    }
    string held = NewTemp();
    var inner = ArrayMethod(VecView(new Expr(held, vec.Type)), name, args, scope, at);
    if (inner == null) {
      return null;
    }
    string code = $"({{ {CType(vec.Type)} {held} = {NullChecked(vec.Code, vec.Type)}; {LockCheck(held, vec.Type)}{inner.Value.Code}; }})";
    return new Expr(code, "void");
  }
}
