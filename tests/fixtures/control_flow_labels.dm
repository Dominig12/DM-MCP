// Isolated control-transfer regression for real DreamMaker/DreamDaemon.
// Static CFG tests use independent fixtures in navigation.py.
/proc/control_flow_labels_expect(name, actual, expected)
    if(actual != expected)
        CRASH("DM_MCP_LABELS_FAILED [name]: [actual] != [expected]")
    return 1

/proc/control_flow_labels_classic()
    var/result = 0
    outer:
        for(var/i = 0; i < 3; i++)
            for(var/j = 0; j < 2; j++)
                result++
                continue outer
            result += 100
    return result

/proc/control_flow_labels_while()
    var/i = 0
    outer:
        while(i < 3)
            i++
            continue outer
            i += 100
    return i

/proc/control_flow_labels_do()
    var/i = 0
    outer:
        do
            i++
            continue outer
            i += 100
        while(i < 3)
    return i

/proc/control_flow_labels_list()
    var/result = 0
    outer:
        for(var/i in list(1, 2, 3))
            result += i
            continue outer
            result += 100
    return result

/proc/control_flow_labels_range()
    var/result = 0
    outer:
        for(var/i = 1 to 3)
            result += i
            continue outer
            result += 100
    return result

/proc/control_flow_labels_key_value()
    var/result = 0
    outer:
        for(var/key, value in list("a" = 1, "b" = 2))
            if(!key)
                CRASH("DM_MCP_LABELS_FAILED key binding")
            result += value
            continue outer
            result += 100
    return result

/proc/control_flow_labels_infinite()
    var/i = 0
    outer:
        for()
            i++
            if(i < 3)
                continue outer
            break
    return i

/proc/control_flow_labels_block_break()
    var/result = 0
    outer:
        result = 1
        break outer
        result = 100
    return result

/proc/control_flow_labels_break_tail()
    var/result = 0
    outer:
        while(1)
            result = 1
            break outer
        result += 100
    return result

/proc/control_flow_labels_forward()
    var/result = 0
    goto done
    result = 100
    done:
        result++
    return result

/proc/control_flow_labels_backward()
    var/result = 0
    again:
        result++
    if(result < 3)
        goto again
    return result

/proc/control_flow_labels_goto_backward_same_block()
    var/result = 0
    again:
        result++
        if(result >= 3)
            return result
    goto again
    return 100

/proc/control_flow_labels_goto_block_forward()
    var/result = 0
    goto finish
    result = 100
    finish:
        result = 1
        result += 2
    return result

/proc/control_flow_labels_goto_declaration_crossing()
    var/result = 0
    goto after_decl
    var/local = 5
    after_decl:
        result = isnull(local) ? 1 : local
    return result

/proc/control_flow_labels_break_try()
    var/result = 0
    try
        outer:
            try
                break outer
            catch(var/e)
                result = 100 + e
        throw 5
    catch(var/e)
        result += e
    return result

/proc/control_flow_labels_continue_try()
    var/result = 0
    try
        outer:
            for(var/i = 0; i < 2; i++)
                try
                    result++
                    continue outer
                catch(var/e)
                    result = 100 + e
        throw 5
    catch(var/e)
        result += e
    return result

/proc/control_flow_labels_goto_try()
    var/result = 0
    try
        try
            goto outside_inner
        catch(var/e)
            result = 100 + e
        outside_inner:
            throw 5
    catch(var/e)
        result += e
    return result

/proc/control_flow_labels_verified()
    if(!control_flow_labels_expect("classic", control_flow_labels_classic(), 3))
        return 0
    if(!control_flow_labels_expect("while", control_flow_labels_while(), 3))
        return 0
    if(!control_flow_labels_expect("do", control_flow_labels_do(), 3))
        return 0
    if(!control_flow_labels_expect("list", control_flow_labels_list(), 6))
        return 0
    if(!control_flow_labels_expect("range", control_flow_labels_range(), 6))
        return 0
    if(!control_flow_labels_expect("key_value", control_flow_labels_key_value(), 3))
        return 0
    if(!control_flow_labels_expect("infinite", control_flow_labels_infinite(), 3))
        return 0
    if(!control_flow_labels_expect("block_break", control_flow_labels_block_break(), 1))
        return 0
    if(!control_flow_labels_expect("break_tail", control_flow_labels_break_tail(), 1))
        return 0
    if(!control_flow_labels_expect("forward", control_flow_labels_forward(), 1))
        return 0
    if(!control_flow_labels_expect("backward", control_flow_labels_backward(), 3))
        return 0
    if(!control_flow_labels_expect("goto_backward_same_block", control_flow_labels_goto_backward_same_block(), 3))
        return 0
    if(!control_flow_labels_expect("goto_block_forward", control_flow_labels_goto_block_forward(), 3))
        return 0
    // BYOND skips the initializer; static analysis intentionally leaves
    // declaration-crossing gotos unsupported instead of modeling a value.
    if(!control_flow_labels_expect("goto_declaration_crossing", control_flow_labels_goto_declaration_crossing(), 1))
        return 0
    if(!control_flow_labels_expect("break_try", control_flow_labels_break_try(), 5))
        return 0
    if(!control_flow_labels_expect("continue_try", control_flow_labels_continue_try(), 7))
        return 0
    if(!control_flow_labels_expect("goto_try", control_flow_labels_goto_try(), 5))
        return 0
    return 1
