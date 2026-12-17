// Real DreamMaker/DreamDaemon regression for cross-procedure throw/catch
// behavior modeled by dm_get_procedure_summary. Static expectations are
// asserted independently in tests/navigation.py.
/proc/interprocedural_exceptions_expect(name, actual, expected)
    if(actual != expected)
        CRASH("DM_MCP_EXCEPTIONS_FAILED [name]: [actual] != [expected]")
    return 1

/proc/interprocedural_throw_value(value, fallback)
    throw value

/proc/interprocedural_throw_constant(value)
    throw 7

/proc/interprocedural_catch_value(value, fallback)
    try
        interprocedural_throw_value(value, fallback)
    catch(var/exception/caught)
        return caught
    return fallback

/proc/interprocedural_catch_constant(value)
    try
        interprocedural_throw_constant(value)
    catch(var/caught)
        return 5
    return value

/proc/interprocedural_maybe_throw(flag, value, fallback)
    if(flag)
        throw value
    return fallback

/proc/interprocedural_catch_maybe(flag, value, fallback)
    var/result = fallback
    try
        result = interprocedural_maybe_throw(flag, value, fallback)
    catch(var/caught)
        result = caught
    return result

/proc/interprocedural_propagate(flag, value, fallback)
    try
        interprocedural_maybe_throw(flag, value, fallback)
    catch(var/caught)
        throw caught
    return fallback

/proc/interprocedural_catch_propagate(flag, value, fallback)
    try
        return interprocedural_propagate(flag, value, fallback)
    catch(var/caught)
        return caught + 100

/proc/interprocedural_nested_rethrow(a, b, c)
    try
        interprocedural_throw_value(a, b)
    catch(var/first)
        try
            throw first + c
        catch(var/second)
            return second
    return b

/proc/interprocedural_exceptions_verified()
    interprocedural_exceptions_expect("catch value", interprocedural_catch_value(11, 99), 11)
    interprocedural_exceptions_expect("catch constant", interprocedural_catch_constant(3), 5)
    interprocedural_exceptions_expect("catch maybe guarded", interprocedural_catch_maybe(1, 13, 17), 13)
    interprocedural_exceptions_expect("catch maybe fallback", interprocedural_catch_maybe(0, 13, 17), 17)
    interprocedural_exceptions_expect("propagate caught", interprocedural_catch_propagate(1, 13, 17), 113)
    interprocedural_exceptions_expect("propagate fallback", interprocedural_catch_propagate(0, 13, 17), 17)
    interprocedural_exceptions_expect("nested rethrow", interprocedural_nested_rethrow(3, 4, 5), 8)
    return 1
