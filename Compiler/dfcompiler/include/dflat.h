/* dflat.h - the C interface of the Dflat runtime for the async operations of a C library (spec 22.9).
   A native of a .dfbind that takes a PromiseSource<T> receives a dflat_promisesource*: the C library owns it and ends it exactly once,
   with one of the three functions below, from any thread. The arrays given to the same native call stay alive and locked for writing
   until then. The functions are defined by the runtime of the program and resolved when the program is linked (static libraries only). */
#ifndef DFLAT_H
#define DFLAT_H

#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

typedef struct dflat_promisesource dflat_promisesource;

/* fires the promise with a copy of value, a T (the C type of T); NULL is null, only for a nullable T (T?) */
void dflat_promisefire(dflat_promisesource* s, const void* value);

/* fails the promise: the exception is made when a wait takes it, by the Failure: function of the .dfbind (code, message), or a
   GenericIOErrorException with the message without one. The message is copied (UTF-8; NULL is empty) */
void dflat_promisefail(dflat_promisesource* s, int32_t code, const char* message);

/* gives the source up without firing: the promise fails with YouDidNotKeepYourPromiseException */
void dflat_promisedrop(dflat_promisesource* s);

#ifdef __cplusplus
}
#endif

#endif
