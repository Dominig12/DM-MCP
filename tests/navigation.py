import hashlib, json, os, queue, signal, subprocess, sys, tempfile, threading
from pathlib import Path
exe=str(Path(sys.argv[1]).resolve())
def kill_pid(pid):
    if os.name=="nt":
        subprocess.run(["taskkill","/F","/PID",str(pid)],stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL,check=True)
    else:
        os.kill(pid,signal.SIGKILL)
def suspend_pid(pid):
    if os.name=="nt":
        import ctypes
        kernel=ctypes.windll.kernel32
        ntdll=ctypes.windll.ntdll
        kernel.OpenProcess.argtypes=[ctypes.c_uint32,ctypes.c_int,ctypes.c_uint32]
        kernel.OpenProcess.restype=ctypes.c_void_p
        kernel.CloseHandle.argtypes=[ctypes.c_void_p]
        kernel.CloseHandle.restype=ctypes.c_int
        ntdll.NtSuspendProcess.argtypes=[ctypes.c_void_p]
        ntdll.NtSuspendProcess.restype=ctypes.c_long
        handle=kernel.OpenProcess(0x0800,False,pid)
        if not handle:raise OSError("OpenProcess failed for worker "+str(pid))
        try:
            status=ntdll.NtSuspendProcess(handle)
            if status!=0:raise OSError("NtSuspendProcess failed with status "+str(status))
        finally:kernel.CloseHandle(handle)
    else:
        os.kill(pid,signal.SIGSTOP)
def process_alive(pid):
    if os.name=="nt":
        result=subprocess.run(["tasklist","/FO","CSV","/NH","/FI","PID eq "+str(pid)],
            capture_output=True,text=True)
        return ('"'+str(pid)+'"') in result.stdout
    try:
        os.kill(pid,0)
        return True
    except ProcessLookupError:
        return False
    except PermissionError:
        return True
def wait_process_dead(pid,timeout=5):
    deadline=time.monotonic()+timeout
    while time.monotonic()<deadline:
        if not process_alive(pid):return
        time.sleep(.05)
    raise AssertionError("worker process remained alive: "+str(pid))
with tempfile.TemporaryDirectory() as temp, tempfile.TemporaryDirectory() as journal_dir:
    root=Path(temp)
    (root/"probe.dme").write_text('#include "probe.dm"\n#include "other.dm"\n',encoding="utf-8")
    (root/"probe.dm").write_text('#define PROBE_MACRO 42\n/datum/probe\n    var/probe_value = PROBE_MACRO\n    proc/probe_run()\n        return probe_value\n/datum/probe/child_a\n    var/child_a_value = 1\n/datum/probe/child_b\n    var/child_b_value = 2\n/datum/probe/child_a/probe_run()\n    return ..()\n/datum/probe/proc/invoke_probe()\n    return src.probe_run()\n#undef PROBE_MACRO\n#define PROBE_MACRO 99\n/datum/probe/child_b/child_b_value = PROBE_MACRO\n/datum/probe/proc/scope_probe(amount)\n    var/local_value = amount\n    local_value += amount\n    return local_value\n/datum/probe/proc/other_scope(amount)\n    var/local_value = amount\n    return local_value\n/datum/probe/proc/type_probe()\n    return /datum/probe\n',encoding="utf-8")
    (root/"other.dm").write_text('/datum/probe/child_b/proc/other_read()\n    return src.probe_value\n/datum/unrelated\n    var/probe_value = 7\n    proc/read()\n        return probe_value\n/proc/other_type_probe()\n    return /datum/probe\n/datum/probe/child_b/probe_value = 10\n/datum/probe/proc/shadow_field()\n    var/probe_value = 3\n    return probe_value\n',encoding="utf-8")
    # Separate fixture keeps the original field-reference counts unchanged.
    with (root/"other.dm").open("a",encoding="utf-8") as fixture:
        fixture.write("/datum/static_reference_probe\n    var/static_probe_value = 11\n/datum/static_reference_probe/child\n/proc/static_reference_read()\n    return /datum/static_reference_probe::static_probe_value\n/proc/static_reference_child_read()\n    return /datum/static_reference_probe/child::static_probe_value\n/datum/static_reference_other\n    var/static_probe_value = 22\n/proc/static_reference_other_read()\n    return /datum/static_reference_other::static_probe_value\n")
    with (root/"other.dm").open("a",encoding="utf-8") as fixture:
        fixture.write("/datum/chain_leaf\n    var/chain_value = 1\n    proc/chain_action()\n        return chain_value\n/datum/chain_middle\n    var/datum/chain_leaf/leaf\n/datum/chain_holder\n    var/datum/chain_middle/middle\n    proc/from_src()\n        return src.middle.leaf.chain_value\n    proc/from_parameter(datum/chain_middle/input)\n        return input.leaf.chain_value\n    proc/from_local()\n        var/datum/chain_middle/local_middle\n        return local_middle.leaf.chain_value\n    proc/from_call()\n        return src.middle.leaf.chain_action()\n    proc/from_safe_dot()\n        return src.middle?.leaf.chain_value\n    proc/dynamic_access()\n        return src.middle:leaf.chain_value\n    proc/untyped_shadow()\n        var/middle\n        return middle.leaf.chain_value\n")
    with (root/"other.dm").open("a",encoding="utf-8") as fixture:
        fixture.write("/proc/cfg_probe(amount)\n    var/value = 0\n    while(amount)\n        if(amount == 1)\n            break\n        amount--\n        if(amount == 2)\n            continue\n        value += amount\n    if(value)\n        return value\n    else\n        return amount\n    value = 99\n/proc/cfg_opaque()\n    spawn(1)\n        return\n    return 0\n")
        fixture.write("/proc/rd_probe(amount)\n    var/value = 0\n    if(amount)\n        value = 1\n    else\n        value = 2\n    while(amount)\n        value += amount\n        amount--\n    return value\n/proc/rd_shadow(amount)\n    var/value = 0\n    if(amount)\n        var/value = 1\n        return value\n    return value\n")
        fixture.write("/proc/rd_late(amount)\n    amount += 1\n    var/value = amount\n    return value\n")
        fixture.write("/proc/boundary_add(a,b=2)\n    return a+b\n/proc/boundary_caller(x,y)\n    var/result = boundary_add(x,y*2)\n    result += boundary_add(x)\n    return result\n/proc/boundary_named(x)\n    return boundary_add(a=x,b=3)\n/proc/boundary_nested(x)\n    return boundary_add(boundary_add(x,1),2)\n")
        fixture.write("/proc/summary_pick(a,b)\n    return a\n/proc/summary_middle(x,y)\n    var/result = summary_pick(y,x)\n    result = summary_pick(result,x)\n    return result\n/proc/summary_top(a,b,c)\n    return summary_middle(a,b)+summary_pick(c,a)\n/proc/summary_recursive(x)\n    return summary_recursive(x)\n/proc/summary_omitted(x)\n    return boundary_add(x)\n/proc/summary_named(x)\n    return boundary_add(a=x,b=2)\n/proc/summary_branch(x)\n    if(x)\n        return 1\n    return 2\n/proc/summary_overwrite(x,y)\n    var/result = x\n    result = y\n    return result\n")
        fixture.write("/proc/summary_join(flag,x,y)\n    var/result = x\n    if(flag)\n        result = y\n    return result\n/proc/summary_early(flag,x,y)\n    if(flag)\n        return x\n    else\n        var/local_result = y\n        return local_result\n/proc/summary_guard(flag,x,y)\n    if(flag)\n        return x\n    return y\n/proc/summary_definite(flag,x,y,z)\n    var/result = x\n    if(flag)\n        result = y\n    else\n        result = z\n    return result\n/proc/summary_reset(flag,x,y,z)\n    var/result = x\n    if(flag)\n        result = y\n    result = z\n    return result\n/proc/summary_branch_call(a,b,c)\n    return summary_join(c,b,a)\n/proc/summary_nested(a,b,x,y)\n    if(a)\n        if(b)\n            return x\n    return y\n/proc/summary_missing(flag,x)\n    if(flag)\n        return x\n/proc/summary_loop(x)\n    while(x)\n        x = x - 1\n    return x\n/proc/summary_shadow(flag,x)\n    if(flag)\n        var/x = 1\n        return x\n    return x\n/proc/summary_scoped(flag,x)\n    if(flag)\n        var/temporary = x\n    else\n        var/temporary = 0\n    return x\n")
        fixture.write("/proc/summary_loop_chain(flag,x)\n    var/a = 0\n    var/b = 0\n    var/c = 0\n    while(flag)\n        a = b\n        b = c\n        c = x\n    return a\n/proc/summary_loop_guard(flag,x,y)\n    var/result = 0\n    while(flag)\n        result = y\n        flag = x\n    return result\n/proc/summary_loop_return(flag,choice,x,y)\n    while(flag)\n        if(choice)\n            return x\n        flag = 0\n    return y\n/proc/summary_loop_overwrite(flag,x,y)\n    var/result = 0\n    while(flag)\n        result = x\n    result = y\n    return result\n/proc/summary_loop_call(x,flag)\n    return summary_loop_chain(flag,x)\n/proc/summary_loop_jump(flag,x)\n    while(flag)\n        if(x)\n            break\n        continue\n    return x\n")
        fixture.write("/proc/summary_break_value(flag,x,y)\n    var/result = x\n    while(flag)\n        result = y\n        break\n    return result\n/proc/summary_continue_value(flag,x,y)\n    var/result = x\n    while(flag)\n        result = y\n        continue\n        result = unknown_summary_global\n    return result\n/proc/summary_jump_overwrite(flag,x,y)\n    var/result = 0\n    while(flag)\n        result = x\n        break\n    result = y\n    return result\n/proc/summary_do_once(x,y)\n    var/result = x\n    do\n        result = y\n    while(0)\n    return result\n/proc/summary_do_return(x)\n    do\n        return x\n    while(0)\n/proc/summary_do_break(x,y)\n    var/result = x\n    do\n        result = y\n        break\n    while(0)\n    return result\n/proc/summary_nested_jump(outer,inner,x,y)\n    var/result = x\n    while(outer)\n        while(inner)\n            result = y\n            break\n        break\n    return result\n")
        fixture.write("/proc/summary_rec_swap(flag,x,y)\n    if(flag)\n        return x\n    return summary_rec_swap(flag,y,x)\n/proc/summary_mutual_a(flag,x,y)\n    if(flag)\n        return x\n    return summary_mutual_b(flag,x,y)\n/proc/summary_mutual_b(flag,x,y)\n    if(flag)\n        return y\n    return summary_mutual_a(flag,x,y)\n/proc/summary_rec_caller(a,b,c,unused)\n    return summary_mutual_a(c,a,b)\n/proc/summary_rec_bad_a(flag,x)\n    if(flag)\n        return summary_rec_bad_b(flag,x)\n    return x\n/proc/summary_rec_bad_b(flag,x)\n    var/result = summary_rec_bad_a(flag,x)\n    return result + unknown_summary_global\n/proc/summary_rec_bad_caller(flag,x)\n    return summary_rec_bad_a(flag,x)\n/var/global/unknown_summary_global = 1\n")
        fixture.write("/proc/cfg_switch(flag,value)\n    switch(flag)\n        if(0)\n            value = 1\n        if(1, 2)\n            value = 2\n        if(3 to 5)\n            value = 3\n        else\n            value = 4\n    return value\n/proc/cfg_switch_loop(flag)\n    while(flag)\n        switch(flag)\n            if(1)\n                break\n            if(2)\n                continue\n        flag = 0\n    return 0\n/proc/rd_switch(flag)\n    var/result = 0\n    switch(flag)\n        if(0)\n            result = 1\n        if(1)\n            result = 2\n        else\n            result = 3\n    return result\n")
        fixture.write("/proc/cfg_for_loops(flag,list)\n    for(var/i = 0; i < 3; i++)\n        flag = i\n    for(var/item in list)\n        flag = item\n    for(var/key, value in list)\n        flag = value\n    for(var/n = 1 to 3 step 1)\n        flag = n\n    for()\n        break\n    return flag\n/proc/rd_for_var(limit)\n    var/total = 0\n    for(var/i = 0; i < limit; i++)\n        total = total + i\n    return total\n/proc/rd_for_item(items)\n    var/result = 0\n    for(var/item in items)\n        result = item\n    return result\n")
        fixture.write("/proc/cfg_try_catch(flag,x)\n    try\n        if(flag)\n            throw x\n        try\n            throw x\n        catch(var/inner)\n            throw inner\n        return x\n    catch(var/exception/e)\n        return e\n    return 0\n/proc/cfg_try_crash(flag)\n    try\n        if(flag)\n            CRASH(\"boom\")\n        throw flag\n    catch(var/exception/e)\n        return e\n    return 0\n/proc/cfg_try_multi(flag)\n    try\n        throw flag\n    catch(var/a, var/b)\n        return a\n    return flag\n/proc/cfg_try_no_throw(flag)\n    try\n        flag = 0\n    catch(e)\n        return e\n    return flag\n/proc/cfg_try_rethrow(flag,x)\n    try\n        try\n            throw x\n        catch(inner)\n            throw inner\n    catch(outer)\n        throw outer\n    return flag\n/proc/rd_try(flag,x)\n    var/result = 0\n    try\n        if(flag)\n            throw x\n        result = x\n    catch(var/e)\n        result = e\n    return result\n/proc/rd_try_shadow(flag,x,y)\n    var/e = x\n    try\n        if(flag)\n            throw y\n        e = x\n    catch(var/e)\n        return e\n    return e\n")
        fixture.write("/proc/summary_switch_select(flag,x,y)\n    switch(flag)\n        if(0)\n            return x\n        if(1, 2)\n            return y\n        if(3 to 5)\n            return x + y\n        else\n            return x - y\n/proc/summary_switch_missing(flag,x)\n    var/result = 0\n    switch(flag)\n        if(1)\n            result = x\n    return result\n/proc/summary_switch_early(flag,x,y)\n    switch(flag)\n        if(0)\n            return x\n        if(1)\n            return y\n    return y\n/proc/summary_switch_loop(flag,x,y)\n    var/result = x\n    while(flag)\n        switch(flag)\n            if(1)\n                result = y\n                break\n        result = 0\n    return result\n/proc/summary_switch_continue(flag,x,y)\n    var/result = x\n    while(flag)\n        switch(flag)\n            if(1)\n                result = y\n                continue\n        result = 0\n        break\n    return result\n/proc/summary_switch_contains_loop(flag,x)\n    var/result = 0\n    switch(flag)\n        if(0)\n            while(flag)\n                result = x\n                flag = 0\n        else\n            result = x\n    return result\n/proc/summary_switch_unsupported(flag)\n    switch(flag)\n        if(0)\n            del flag\n    return flag\n")
        fixture.write("/proc/summary_for_classic(flag,x,y)\n    var/result = x\n    for(var/i = 0; i < flag; i++)\n        result = y\n    return result\n/proc/summary_for_infinite(x,y)\n    var/result = x\n    for()\n        result = y\n        break\n    return result\n/proc/summary_for_iter(items,x)\n    var/result = x\n    for(var/item in items)\n        result = item\n    return result\n/proc/summary_for_iter_outer(items,x,item)\n    for(item in items)\n        x = item\n    return x\n/proc/summary_for_key_value(list,x)\n    var/result = x\n    for(var/key, value in list)\n        result = value + key\n    return result\n/proc/summary_for_range(start,end,step,x)\n    var/result = x\n    for(var/i = start to end step step)\n        result = i\n    return result\n/proc/summary_for_early_return(flag,x,y)\n    for(var/i = 0; i < flag; i++)\n        if(flag)\n            return x\n    return y\n/proc/summary_for_continue(flag,x,y)\n    var/result = x\n    for(var/i = 0; i < flag; i++)\n        if(flag)\n            result = y\n            continue\n        result = 0\n    return result\n/proc/summary_for_compound(flag,x)\n    var/result = x\n    for(var/i = 0; i < flag; i++)\n        result += i\n    return result\n/proc/summary_for_unsupported(flag)\n    for(var/item in unknown_summary_global)\n        return item\n    return flag\n")
        fixture.write("/proc/summary_try_throw(x,y)\n    try\n        throw x\n    catch(var/exception/e)\n        return e\n    return y\n/proc/summary_try_typed(x)\n    try\n        throw x\n    catch(var/string/e)\n        return e\n    return x\n/proc/summary_try_join(flag,x,y)\n    var/result = y\n    try\n        if(flag)\n            throw x\n        result = x\n    catch(var/e)\n        result = e\n    return result\n/proc/summary_try_shadow(flag,x,y)\n    var/e = y\n    try\n        if(flag)\n            throw x\n    catch(var/e)\n        e = x\n    return e\n/proc/summary_try_shadow_break(flag,x,y)\n    var/e = y\n    while(flag)\n        try\n            throw x\n        catch(var/e)\n            break\n    return e\n/proc/summary_try_rethrow(flag,x,y)\n    try\n        try\n            if(flag)\n                throw x\n        catch(e)\n            throw e + y\n    catch(e)\n        return e\n    return y\n/proc/summary_try_rethrow_value(x,y)\n    try\n        try\n            throw x\n        catch(e)\n            throw e\n    catch(e)\n        return e\n    return y\n/proc/summary_try_crash(flag,x,y)\n    try\n        if(flag)\n            CRASH(\"bad\")\n        throw x\n    catch(e)\n        return e\n    return y\n/proc/summary_try_no_throw(x,y)\n    try\n        var/local = x\n    catch(e)\n        return e\n    return y\n/proc/summary_try_no_throw_catch_read(x,y)\n    try\n        var/local = x\n    catch(e)\n        return e + unknown_summary_global\n    return y\n/proc/summary_try_loop(flag,x,y)\n    var/result = x\n    while(flag)\n        try\n            if(flag)\n                throw x\n            result = y\n            break\n        catch(e)\n            result = e\n            continue\n    return result\n/proc/summary_try_unsupported(flag,x)\n    try\n        if(flag)\n            throw x\n    catch(a, b)\n        return a\n    return x\n/proc/summary_try_bad_read(flag,x)\n    try\n        if(flag)\n            throw x\n    catch(e)\n        return e + unknown_summary_global\n    return x\n/proc/summary_try_bad_throw(x)\n    throw unknown_summary_global\n/proc/summary_throw_uncaught(x)\n    throw x\n/proc/summary_crash_only(x)\n    CRASH(\"stop\")\n")
        fixture.write("/proc/cfg_label_block(flag)\n    var/value = 0\n    finish:\n        value = 1\n        if(flag)\n            break finish\n        value = 2\n    return value\n/proc/cfg_label_nested(flag)\n    outer:\n        while(flag)\n            while(flag)\n                switch(flag)\n                    if(1)\n                        break outer\n                    else\n                        continue outer\n            flag = 0\n    return flag\n")
        fixture.write("/proc/cfg_label_classic(flag)\n    outer:\n        for(var/i = 0; i < flag; i++)\n            while(flag)\n                continue outer\n    return flag\n/proc/cfg_label_do(flag)\n    outer:\n        do\n            while(flag)\n                continue outer\n        while(flag)\n    return flag\n/proc/cfg_label_iterator(items,flag)\n    outer:\n        for(var/item in items)\n            while(flag)\n                continue outer\n    return flag\n/proc/cfg_label_infinite(flag)\n    outer:\n        for()\n            while(flag)\n                continue outer\n            break outer\n    return flag\n/proc/cfg_label_range(flag)\n    outer:\n        for(var/i = 1 to 3)\n            while(flag)\n                continue outer\n    return flag\n/proc/cfg_label_key_value(items,flag)\n    outer:\n        for(var/key, value in items)\n            while(flag)\n                continue outer\n    return flag\n")
        fixture.write("/proc/cfg_label_missing(flag)\n    while(flag)\n        break missing_label\n    return flag\n/proc/cfg_label_expired(flag)\n    finished:\n        flag = 0\n    break finished\n    return flag\n/proc/cfg_label_continue_block(flag)\n    outer:\n        flag = 0\n        continue outer\n    return flag\n/proc/cfg_label_continue_multiple(flag)\n    outer:\n        while(flag)\n            continue outer\n        flag = 0\n    return flag\n/proc/cfg_label_duplicate(flag)\n    duplicate:\n        duplicate:\n            while(flag)\n                break duplicate\n        flag = 7\n    return flag\n/proc/cfg_label_spawn(flag)\n    outer:\n        while(flag)\n            spawn(0)\n                break outer\n            break\n    return flag\n/proc/cfg_goto_forward(flag)\n    goto later\n    flag = 0\n    later:\n        flag = 1\n    return flag\n/proc/cfg_goto_backward(flag)\n    earlier:\n        flag = 1\n    goto earlier\n    return flag\n")
        fixture.write("/proc/cfg_goto_inventory(flag)\n    goto target\n    var/local = flag\n    target:\n        flag = local\n    if(flag)\n        target:\n            flag = 2\n    return flag\n/proc/cfg_goto_regions(flag)\n    try\n        goto outside\n    catch(e)\n        goto outside\n    outside:\n        flag = 1\n    return flag\n/proc/cfg_goto_descendant(flag)\n    goto inner\n    if(flag)\n        inner:\n            flag = 1\n    return flag\n/proc/cfg_goto_opaque(flag)\n    goto target\n    spawn(0)\n        target:\n            flag = 1\n    return flag\n/proc/cfg_goto_other(flag)\n    if(flag)\n        goto sibling\n    else\n        sibling:\n            flag = 1\n    return flag\n")
        fixture.write("/proc/cfg_goto_cap(flag)\n    goto repeated\n    if(flag == 0)\n        repeated:\n            flag = 0\n    if(flag == 1)\n        repeated:\n            flag = 1\n    if(flag == 2)\n        repeated:\n            flag = 2\n    if(flag == 3)\n        repeated:\n            flag = 3\n    if(flag == 4)\n        repeated:\n            flag = 4\n    if(flag == 5)\n        repeated:\n            flag = 5\n    if(flag == 6)\n        repeated:\n            flag = 6\n    if(flag == 7)\n        repeated:\n            flag = 7\n    if(flag == 8)\n        repeated:\n            flag = 8\n    if(flag == 9)\n        repeated:\n            flag = 9\n    return flag\n/proc/cfg_goto_missing(flag)\n    goto absent_label\n    return flag\n")
        fixture.write("/proc/cfg_goto_block(flag)\n    var/value = 0\n    goto finish\n    value = 100\n    finish:\n        value = 1\n        value += 2\n    return value\n/proc/cfg_goto_declaration(flag)\n    goto after\n    var/local = flag\n    after:\n        return local\n/proc/cfg_goto_duplicate(flag)\n    goto repeat\n    repeat:\n        flag = 1\n    if(flag)\n        repeat:\n            flag = 2\n    return flag\n/proc/cfg_goto_spawn_sameblock(flag)\n    goto done\n    spawn(0)\n        flag = 0\n    done:\n        return flag\n/proc/rd_goto_forward(flag)\n    var/value = 0\n    goto done\n    value = 1\n    done:\n        value = value + flag\n    return value\n/proc/rd_goto_backward()\n    var/value = 0\n    again:\n        value++\n        if(value >= 3)\n            return value\n    goto again\n    return value\n")
        fixture.write("/proc/cfg_label_try(flag)\n    var/value = 0\n    outer:\n        while(flag)\n            try\n                switch(flag)\n                    if(1)\n                        value = 1\n                        break outer\n                    else\n                        throw flag\n            catch(e)\n                value = 2\n                continue outer\n            value = 3\n    return value\n")
        fixture.write("/proc/rd_label_loop(flag)\n    var/value = 0\n    outer:\n        while(flag)\n            while(flag)\n                if(flag == 1)\n                    value = 1\n                    break outer\n                value = 2\n                continue outer\n                value = 3\n    return value\n/proc/rd_label_shadow(flag)\n    var/value = 0\n    scope:\n        var/value = 1\n        value += 1\n        break scope\n    return value\n")
        fixture.write("/proc/signature_text_target(a,b)\n    return a-b\n/proc/signature_text_caller()\n    return signature_text_target(10,20)\n")
        fixture.write("/proc/signature_effect_target(a,b)\n    return a+b\n/proc/signature_effect_mutation(i)\n    return signature_effect_target(i++,i)\n/proc/signature_effect_nested(i)\n    return signature_effect_target(boundary_add(i,1),i)\n/proc/signature_effect_literal()\n    return signature_effect_target(1,2)\n/proc/signature_effect_named(i)\n    return signature_effect_target(a=i++,b=i)\n")
        fixture.write("/proc/signature_defaults(a,b=a,c=b)\n    return a+b+c\n/datum/signature_base\n    proc/signature_family(a,b=2)\n        return a+b\n/datum/signature_child\n    parent_type = /datum/signature_base\n    proc/signature_family(a,b=2)\n        return ..()\n/datum/signature_mismatch\n    parent_type = /datum/signature_base\n    proc/signature_family(a,c=2)\n        return a+c\n/datum/signature_unrelated\n    proc/signature_family(a,b=2)\n        return a+b\n")
        fixture.write("/proc/local_rename_probe()\n    var/rename_outer = 1\n    if(rename_outer)\n        var/rename_inner = 2\n        rename_inner += rename_outer\n    return rename_outer\n/proc/local_rename_unrelated()\n    var/rename_unrelated = 3\n    return rename_unrelated\n")
        fixture.write("/datum/type_move_source\n    var/move_value = 1\n/datum/type_move_source/child\n    var/child_value = 2\n/datum/type_move_external\n    parent_type = /datum/type_move_source/child\n/datum/type_move_external/leaf\n    var/leaf_value = 3\n/datum/type_move_destination_parent\n    var/target_parent_value = 4\n/datum/type_move_conflict\n/datum/type_move_conflict/child\n    var/existing_value = 5\n")
        fixture.write("/datum/type_move_source\n    var/datum/type_move_source/child/internal_link\n/datum/type_move_destination_parent\n    var/datum/type_move_source/external_link\n    proc/consume_move(datum/type_move_source/child/input)\n        return input\n/var/datum/type_move_source/global_move_link\n/proc/consume_global_move(datum/type_move_source/input)\n    return input\n")
        fixture.write("/proc/type_move_expression_probe()\n    var/datum/type_move_source/local_link = new /datum/type_move_source\n    var/path = /datum/type_move_source/child\n    return path\n")
        fixture.write("/datum/type_move_destination_parent\n    var/move_constant_path = /datum/type_move_source/child\n    var/list/move_constant_paths = list(/datum/type_move_source, list(/datum/type_move_source/child, /datum/type_move_source))\n    var/list/move_associative_paths = list(/datum/type_move_source = /datum/type_move_source/child, /datum/type_move_source/child = list(/datum/type_move_source))\n    var/move_path_string = \"/datum/type_move_source\"\n")
        fixture.write("/datum/type_move_isolated\n    var/isolated_move_value = 1\n    var/datum/type_move_destination_parent/isolated_link\n    proc/isolated_proc(datum/type_move_destination_parent/input) as /datum/type_move_destination_parent\n        return input\n")
        fixture.write("/datum/type_move_eol_lf\n    var/move_eol_marker = 1\n/datum/type_move_eol_crlf\n    var/move_eol_marker = 2\n")
        fixture.write("/datum/type_move_isolated_consumer\n")
        for i in range(18):
            fixture.write(f"    var/datum/type_move_isolated/isolated_link_{i}\n")
        fixture.write("    var/isolated_literal = /datum/type_move_isolated\n    var/list/isolated_associative = list(/datum/type_move_isolated = list(/datum/type_move_isolated, /datum/type_move_destination_parent))\n")
        fixture.write("    proc/consume_isolated(datum/type_move_isolated/input) as /datum/type_move_isolated\n        var/datum/type_move_isolated/isolated_local = input\n        return isolated_local\n")
        fixture.write("/proc/return_isolated_move() as /datum/type_move_isolated\n    return null\n")
        fixture.write("/datum/type_move_binding_base\n    var/inherited_move_value = 1\n    proc/inherited_move_proc()\n        return inherited_move_value\n/datum/type_move_binding_base/leaf\n    inherited_move_value = 2\n    proc/read_binding()\n        return inherited_move_value + inherited_move_proc()\n/datum/type_move_binding_destination\n    var/inherited_move_value = 3\n    proc/inherited_move_proc()\n        return inherited_move_value\n")
        fixture.write("/datum/access_probe\n    var/access_value = 0\n    proc/test_access()\n        access_value = 1\n        access_value += 2\n        ++access_value\n        if(access_value > 0)\n            src.access_value = access_value + 1\n        return access_value * 2\n")
        fixture.write("/proc/inter_throw_value(x,y)\n    throw x\n/proc/inter_throw_constant(x)\n    throw 7\n/proc/inter_catch_value(a,b)\n    try\n        inter_throw_value(a,b)\n    catch(var/e)\n        return e\n    return b\n/proc/inter_catch_constant(x)\n    try\n        inter_throw_constant(x)\n    catch(var/e)\n        return 5\n    return x\n/proc/inter_maybe_throw(flag,x)\n    if(flag)\n        throw x\n    return flag\n/proc/inter_catch_maybe(flag,x)\n    var/result = flag\n    try\n        result = inter_maybe_throw(flag,x)\n    catch(var/e)\n        result = e\n    return result\n/proc/inter_propagate(flag,x,y)\n    var/result = y\n    try\n        inter_maybe_throw(flag,x)\n    catch(var/e)\n        throw e\n    return result\n/proc/inter_inner(x)\n    inter_throw_value(x,x)\n/proc/inter_outer(x)\n    inter_inner(x)\n    return 1\n/proc/inter_nested_rethrow(a,b,c)\n    try\n        inter_throw_value(a,b)\n    catch(var/first)\n        try\n            throw first + c\n        catch(var/second)\n            return second\n    return b\n/proc/inter_mutual_a(flag,x)\n    if(flag)\n        throw x\n    return inter_mutual_b(1,x)\n/proc/inter_mutual_b(flag,x)\n    if(flag)\n        throw x\n    return inter_mutual_a(1,x)\n/proc/inter_crash_callee(flag)\n    CRASH(\"stop\")\n/proc/inter_crash_caller(flag)\n    try\n        inter_crash_callee(flag)\n    catch(var/e)\n        return 1\n    return 2\n/proc/inter_dynamic_caller(target)\n    return target.inter_dynamic_target()\n")
        fixture.write("/proc/spawn_delay_inventory_target(x)\n    return x\n/proc/spawn_async_inventory_target(x)\n    return x\n/proc/spawn_inventory_probe(flag)\n    var/result = flag\n    spawn(spawn_delay_inventory_target(flag))\n        result = spawn_async_inventory_target(flag)\n        return flag\n    result = flag\n    return result\n")
        fixture.write("/proc/fix_always_throw(x)\n    throw x\n/proc/fix_always_crash(x)\n    CRASH(\"stop\")\n/proc/fix_callee_throw(flag,x)\n    if(flag)\n        throw x\n    return 0\n/proc/fix_catch_callee(flag,x)\n    try\n        fix_callee_throw(flag,x)\n    catch(e)\n        return 0\n    return 1\n/proc/fix_rethrow_callee(flag,x,y)\n    var/result = y\n    try\n        fix_callee_throw(flag,x)\n    catch(e)\n        throw e\n    return result\n/proc/fix_iter_throw(x)\n    for(var/item in fix_always_throw(x))\n        return 1\n    return 2\n/proc/fix_iter_crash(x)\n    for(var/item in fix_always_crash(x))\n        return 1\n    return 2\n/proc/fix_ternary(flag,a,b)\n    return flag ? a : b\n/proc/fix_ternary_throw(flag,x)\n    var/result = 0\n    try\n        result = flag ? fix_always_throw(x) : 5\n    catch(e)\n        result = e\n    return result\n/proc/fix_rec_a(flag,x)\n    if(flag)\n        return x\n    fix_rec_a(flag - 1,x)\n    fix_throw_after(x)\n    return 0\n/proc/fix_throw_after(x)\n    throw x\n/proc/fix_do_crash(flag,x)\n    do\n        if(flag) break\n    while(fix_always_crash(x))\n    return 0\n/proc/fix_for_crash(flag,x)\n    for(var/i=0;;i=fix_always_crash(x))\n        if(flag) break\n    return 0\n/proc/fix_switch_case(x)\n    switch(1)\n        if(fix_always_throw(x))\n            return 1\n    return 2\n")
    # Independent review regressions: lexical semantic scopes, linear-subset
    # boundaries and ordered/short-circuit summary selection propagation.
    with (root/"other.dm").open("a",encoding="utf-8") as fixture:
        fixture.write("/proc/review_ir_scope_for(flag)\n    for(var/i = 0; flag; i++)\n        var/body_local = i\n    return flag\n/proc/review_ir_scope_iter(items)\n    for(var/item in items)\n        var/iter_body = item\n    return items\n/proc/review_ir_scope_catch(flag)\n    try\n        throw flag\n    catch(var/e)\n        var/catch_body = e\n    return flag\n")
        params16=",".join(f"p{i}" for i in range(16))
        locals49="".join(f"    var/l{i} = p0\n" for i in range(49))
        statements64="".join("    x = x + 0\n" for _ in range(64))
        fixture.write(f"/proc/review_ir_params16({params16})\n    var/chosen = p15\n    return chosen\n/proc/review_ir_local_capacity({params16})\n{locals49}    return l0\n/proc/review_ir_statements()\n    var/x = 0\n{statements64}    return x\n")
        params17=",".join(f"q{i}" for i in range(17))
        nested="("*80+"p0"+")"*80
        fixture.write(f"/proc/review_ir_params17({params17})\n    return q16\n/proc/review_ir_varargs(...)\n    return 1\n/proc/review_ir_expr_depth(p0)\n    return {nested}\n")
        fixture.write("/proc/review_maybe_crash(flag,x)\n    if(flag)\n        CRASH(\"stop\")\n    return x\n/proc/review_ignore_two(a,b)\n    return 0\n/proc/review_ignore_then_throw(a)\n    throw 1\n/proc/review_sc_crash(flag)\n    flag && fix_always_crash(1)\n    return 7\n/proc/review_sc_crash_or(flag)\n    flag || fix_always_crash(1)\n    return 7\n/proc/review_sc_normal(flag,x)\n    flag && x\n    return 0\n/proc/review_sc_throw_bare(flag,x)\n    flag && fix_always_throw(x)\n    return 1\n/proc/review_sc_throw_caught(flag,x)\n    try\n        flag && fix_always_throw(x)\n    catch(e)\n        return 0\n    return 1\n/proc/review_order_args(flag,x)\n    try\n        review_ignore_two(review_maybe_crash(flag,x), fix_always_throw(x))\n    catch(e)\n        return 0\n    return 1\n/proc/review_order_call(flag,x)\n    try\n        review_ignore_then_throw(review_maybe_crash(flag,x))\n    catch(e)\n        return 0\n    return 1\n/proc/review_throw_ternary(flag,x)\n    try\n        throw (flag ? fix_always_crash(1) : 1)\n    catch(e)\n        return 0\n    return 1\n/proc/review_if_condition_crash(flag,x)\n    if(review_maybe_crash(flag,x))\n        var/a = 1\n    return 0\n/proc/review_switch_condition_crash(flag,x)\n    switch(review_maybe_crash(flag,x))\n        if(1)\n            var/a = 1\n    return 0\n/proc/review_switch_abort(flag,x)\n    switch(flag)\n        if(1)\n            var/local = 0\n        if(fix_always_throw(x))\n            return 2\n    return 3\n/proc/review_for_break_selector(flag)\n    for()\n        if(flag)\n            break\n    return 0\n/proc/review_do_condition_crash(flag,x)\n    do\n        var/a = 1\n    while(review_maybe_crash(flag,x))\n    return 0\n/proc/review_always_return_branch(flag,x)\n    if(flag)\n        return x\n    return 2\n/proc/review_call_unconditional(flag,x)\n    review_always_return_branch(flag,x)\n    return 0\n")
    with (root/"other.dm").open("a",encoding="utf-8") as fixture:
        fixture.write("/proc/review_linear_bool(flag,x)\n    var/result = flag && x\n    return result\n/proc/review_linear_or(flag,x)\n    return flag || x\n")
    # Dedicated fixtures for semantically consistent write/recovery paths.
    with (root/"probe.dm").open("a",encoding="utf-8") as fixture:
        fixture.write("/datum/type_move_transaction\n    var/transaction_probe = 1\n")
        fixture.write("/datum/strict_single\n    var/strict_single_value = 1\n    proc/read_single()\n        return strict_single_value\n/datum/strict_multi\n    var/strict_multi_value = 2\n    proc/read_multi()\n        return strict_multi_value\n")
    with (root/"other.dm").open("a",encoding="utf-8") as fixture:
        fixture.write("/datum/strict_multi/proc/read_multi_other()\n    return src.strict_multi_value\n")
        fixture.write("/datum/type_move_absolute_members/proc/read_absolute_member()\n    return absolute_member_value\n/datum/type_move_absolute_members/var/absolute_member_value = 7\n/datum/type_move_absolute_members/var/datum/type_move_absolute_members/absolute_member_self\n/datum/type_move_absolute_consumer/var/datum/type_move_absolute_members/absolute_member_link\n/datum/type_move_absolute_members/proc/echo_absolute(datum/type_move_absolute_members/input) as /datum/type_move_absolute_members\n    return input\n/datum/type_move_absolute_consumer/proc/echo_external(datum/type_move_absolute_members/input) as /datum/type_move_absolute_members\n    return input\n/datum/type_move_absolute_members/var/absolute_member_literal = /datum/type_move_absolute_members\n")
        fixture.write("/datum/type_move_reopen_probe\n    var/reopen_second = 2\n#if 0\n/datum/type_move_reopen_probe\n    var/reopen_inactive = 3\n#endif\n")
    with (root/"probe.dm").open("a",encoding="utf-8") as fixture:
        fixture.write("/datum/type_move_reopen_probe\n    var/reopen_first = 1\n")
        fixture.write("/datum/type_move_relative\n    var/relative_marker = 1\n    child\n        var/child_marker = 2\n        grandchild\n            var/grandchild_marker = 3\n")
        fixture.write("/datum/type_move_relative_tabs\n\tvar/tab_marker = 1\n\tchild\n\t\tvar/child_marker = 2\n\t\tgrandchild\n\t\t\tvar/grandchild_marker = 3\n")
        fixture.write("/datum/type_move_absolute_members\n    var/absolute_member_marker = 1\n")
        fixture.write("/datum/type_move_multiline\n    var/multiline_marker = 1\n/datum/type_move_multiline_consumer\n    proc/echo_multiline(\n        datum/type_move_multiline/input,\n        datum/type_move_multiline/second\n    ) as /datum/type_move_multiline\n        return input\n")
        fixture.write("/datum/type_move_multiline_literal\n    var/multiline_literal_marker = 1\n/datum/type_move_multiline_literal_consumer\n    var/list/paths = list(\n        /datum/type_move_multiline_literal,\n        /datum/type_move_multiline_literal = list(\n            /datum/type_move_multiline_literal\n        )\n    )\n")
        fixture.write("/datum/type_move_defaults\n    var/default_marker = 1\n/datum/type_move_defaults_consumer\n    proc/echo_defaults(datum/type_move_defaults/input = null, count = -2.5) as /datum/type_move_defaults\n        return input\n    proc/echo_defaults_multi(\n        datum/type_move_defaults/input = null,\n        count = 3\n    ) as /datum/type_move_defaults\n        return input\n")
        fixture.write("/datum/type_move_explicit_same\n    parent_type = /datum\n    var/move_explicit_marker = 1\n")
    with (root/"other.dm").open("a",encoding="utf-8") as fixture:
        fixture.write("#define ORIGIN_WRAP(a,b) ((a)+(b)+(b))\n/proc/origin_argument_probe()\n    return ORIGIN_WRAP(11, (22+3))\n#undef ORIGIN_WRAP\n#define ORIGIN_WRAP(left,right) ((left)+(left)+(right))\n/proc/origin_argument_redefined()\n    return ORIGIN_WRAP(44,55)\n#define ORIGIN_BRACKET(a,b,c) (1)\n/proc/origin_argument_bracket()\n    return ORIGIN_BRACKET([1, 2], 3)\n#define ORIGIN_STRINGIFY(x) #x\n#define ORIGIN_PASTE(x,y) x ## y\n")
    with (root/"other.dm").open("a",encoding="utf-8") as fixture:
        fixture.write("#define ORIGIN_GRAPH_LEAF 7\n#define ORIGIN_GRAPH_MIDDLE ORIGIN_GRAPH_LEAF\n#define ORIGIN_GRAPH_ROOT(x) (ORIGIN_GRAPH_MIDDLE+(x))\n#define ORIGIN_GRAPH_SHADOW(ORIGIN_GRAPH_LEAF) ORIGIN_GRAPH_LEAF\n#define ORIGIN_GRAPH_CYCLE_A ORIGIN_GRAPH_CYCLE_B\n#define ORIGIN_GRAPH_CYCLE_B ORIGIN_GRAPH_CYCLE_A\n/proc/origin_graph_use()\n    return ORIGIN_GRAPH_ROOT(1) + ORIGIN_GRAPH_LEAF\n")
    # Deliberately test both physical newline encodings on each OS, not
    # only Python's platform default. Preserve all other fixture bytes.
    other_path=root/"other.dm"
    other_bytes=other_path.read_bytes()
    for eol_name,eol in (("lf",b"\n"),("crlf",b"\r\n")):
        old=b"/datum/type_move_eol_"+eol_name.encode("ascii")
        start=other_bytes.index(old)
        end=other_bytes.index(b"\n",start)+1
        other_bytes=other_bytes[:start]+other_bytes[start:end].rstrip(b"\r\n")+eol+other_bytes[end:]
    other_path.write_bytes(other_bytes)
    (root/"inactive.dm").write_text('// deliberately not included\n',encoding="utf-8")
    (root/"type_move_relative_transaction.dmm").write_text('"a" = (/datum/type_move_relative/child,/datum/type_move_relative/child/grandchild,/turf,/area)\n\n(1,1,1) = {"\na\n"}\n',encoding="utf-8")
    (root/"type_move_parent_transaction.dmm").write_text('"a" = (/datum/type_move_binding_base/leaf,/turf,/area)\n\n(1,1,1) = {"\na\n"}\n',encoding="utf-8")
    (root/"type_move_transaction.dmm").write_text('"a" = (/datum/type_move_transaction,/turf,/area)\n\n(1,1,1) = {"\na\n"}\n',encoding="utf-8")
    (root/"type_move_isolated.dmm").write_text('"a" = (/datum/type_move_isolated,/turf,/area)\n"b" = (/datum/type_move_isolated_consumer{isolated_literal = /datum/type_move_isolated},/turf,/area)\n\n(1,1,1) = {"\nab\n"}\n',encoding="utf-8")
    (root/"type_move.dmm").write_text('"a" = (/datum/type_move_source{move_value = 7},/datum/type_move_source/child,/turf,/area)\n"b" = (/turf,/area)\n"c" = (/datum/type_move_source/child,/turf,/area)\n\n(1,1,1) = {"\nab\nba\n"}\n',encoding="utf-8")
    (root/"type_move_overrides.dmm").write_text('"a" = (/datum/type_move_destination_parent{direct_link = /datum/type_move_source; nested_links = list(/datum/type_move_source/child, /datum/type_move_source, /datum/type_move_source); string_link = "/datum/type_move_source"},/turf,/area)\n"b" = (/datum/type_move_source{direct_link = /datum/type_move_source/child},/turf,/area)\n\n(1,1,1) = {"\naa\n"}\n',encoding="utf-8")
    env=dict(os.environ,DM_MCP_ROOT=str(root),DM_MCP_TOOL_GROUPS="all")
    env["DM_MCP_ALLOW_REFACTOR_WRITE"]="1"
    env["DM_MCP_REFACTOR_JOURNAL_DIR"]=journal_dir
    for key in ("DM_MCP_CONFIG","DM_MCP_DME","DM_MCP_NAVIGATION_BACKEND","DM_MCP_SEMANTIC_RESIDENCY"):env.pop(key,None)
    p=subprocess.Popen([exe],stdin=subprocess.PIPE,stdout=subprocess.PIPE,text=True,encoding="utf-8",env=env)
    q=queue.Queue()
    def reader(process,out):
        try:
            for line in process.stdout:out.put(json.loads(line))
        finally:out.put(None)
    threading.Thread(target=reader,args=(p,q),daemon=True).start()
    seq=0
    def request(method,params=None):
        global seq
        seq+=1
        p.stdin.write(json.dumps(dict(jsonrpc="2.0",id=seq,method=method,params=params or {}))+"\n");p.stdin.flush()
        while True:
            result=q.get(timeout=320)
            assert result is not None,"MCP exited"
            if result.get("id")==seq:
                assert "error" not in result,result
                return result["result"]
    def call(tool,**args):
        result=request("tools/call",dict(name=tool,arguments=args))
        assert not result.get("isError"),result
        return json.loads(result["content"][0]["text"])
    def restart_host(extra_env=None):
        global p,q
        if p.poll() is None:
            p.stdin.close()
            try:p.wait(timeout=10)
            except subprocess.TimeoutExpired:p.kill();p.wait(timeout=5)
        host_env=dict(env)
        host_env.pop("DM_MCP_TEST_CRASH_AFTER_REFACTOR_WRITES",None)
        if extra_env:host_env.update(extra_env)
        p=subprocess.Popen([exe],stdin=subprocess.PIPE,stdout=subprocess.PIPE,text=True,encoding="utf-8",env=host_env)
        q=queue.Queue()
        threading.Thread(target=reader,args=(p,q),daemon=True).start()
        request("initialize",dict(protocolVersion="2025-03-26",capabilities={},clientInfo=dict(name="recovery",version="1")))
        p.stdin.write(json.dumps(dict(jsonrpc="2.0",method="notifications/initialized"))+"\n");p.stdin.flush()
    def run_tool_expecting_crash(tool,args):
        p.stdin.write(json.dumps(dict(jsonrpc="2.0",id=900000,method="tools/call",
            params=dict(name=tool,arguments=args)))+"\n");p.stdin.flush()
        try:code=p.wait(timeout=30)
        except subprocess.TimeoutExpired:
            p.kill();p.wait(timeout=5)
            raise AssertionError("fault-injected host did not terminate")
        assert code!=0,"fault-injected host exited successfully"
    def wait_for_signal(path,timeout=5):
        deadline=time.monotonic()+timeout
        while time.monotonic()<deadline:
            if Path(path).exists():return
            if p.poll() is not None:raise AssertionError("MCP host exited while waiting for test signal")
            time.sleep(.02)
        raise AssertionError("timed out waiting for test signal: "+str(path))
    try:
        request("initialize",dict(protocolVersion="2025-03-26",capabilities={},clientInfo=dict(name="navigation",version="1")))
        p.stdin.write(json.dumps(dict(jsonrpc="2.0",method="notifications/initialized"))+"\n");p.stdin.flush()
        config=call("dm_get_project_config")
        assert config["navigationBackend"]=="native" and config["semanticResidency"]=="single",config
        for query,kind,name in [("/datum/probe","type","probe"),("var/probe_value","var","probe_value"),("proc/probe_run","proc","probe_run"),("#PROBE_MACRO","macro","PROBE_MACRO")]:
            found=call("dm_search_symbols",query=query)
            assert found["backend"]=="native",found
            assert any(x["name"]==name and x["symbolType"]==kind and x["location"]["line"]>=1 for x in found["items"]),found
        tree=call("dm_get_type",path="/datum/probe",limit=1)
        assert tree["backend"]=="native" and tree["vars"][0]["name"]=="probe_value",tree
        assert tree["pages"]["children"]["total"]==2 and tree["pages"]["children"]["nextOffset"]==1,tree
        second=call("dm_get_type",path="/datum/probe",limit=1,childrenOffset=1,expectedRevision=tree["revision"])
        assert second["children"][0]["name"]=="child_b",second
        assert call("dm_get_type",path="/datum/probe",limit=1)==tree
        stale=call("dm_get_type",path="/datum/probe",expectedRevision=tree["revision"]+1)
        assert "error" in stale,stale
        page=call("dm_search_symbols",query="/datum/probe",limit=1)
        next_page=call("dm_search_symbols",query="/datum/probe",limit=1,offset=page["nextOffset"],expectedRevision=page["revision"])
        assert next_page["items"][0]["path"]!=page["items"][0]["path"],next_page
        status=call("dm_index_status")
        assert status["graphStarts"]==1 and status["workerStarts"]==0 and status["graphCacheHits"]>=1,status
        perf=call("dm_get_performance")
        assert perf["processes"]["languageServer"] is None and perf["processes"]["semanticWorker"] is not None,perf
        doc=call("dm_document_symbols",file="probe.dm",limit=100)
        assert doc["backend"]=="native" and any(v["name"]=="probe_run" for v in doc["items"]),doc
        assert any(v["name"]=="probe_value" for v in doc["items"]),doc
        assert doc["lastAnnotationLoad"]["cacheHit"] is False and doc["lastAnnotationLoad"]["totalLoads"]==1,doc
        assert doc["lastAnnotationLoad"]["branchMs"]>=0,doc
        doc_page=call("dm_document_symbols",file="probe.dm",limit=1)
        assert doc_page["revision"]==doc["revision"] and doc_page["nextOffset"]==1,doc_page
        doc_second=call("dm_document_symbols",file="probe.dm",limit=1,offset=doc_page["nextOffset"],expectedRevision=doc_page["revision"])
        assert doc_second["items"]==doc["items"][1:2],doc_second
        stale_doc=call("dm_document_symbols",file="probe.dm",limit=1,expectedRevision=doc["revision"]+1)
        assert "error" in stale_doc,stale_doc
        full_tree=call("dm_get_type",path="/datum/probe",limit=100)
        probe_proc_tree=next(v for v in full_tree["procs"] if v["name"]=="probe_run")
        invoke_tree=next(v for v in full_tree["procs"] if v["name"]=="invoke_probe")
        definition=call("dm_get_definition",file="probe.dm",line=5,column=17)
        assert definition["items"][0]["name"]=="probe_value",definition
        assert definition["items"][0]["location"]["line"]==3,definition
        assert definition["lastAnnotationLoad"]["cacheHit"] is True and definition["lastAnnotationLoad"]["branchMs"]==0,definition
        assert definition["lastAnnotationLoad"]["totalLoads"]==1,definition
        macro=call("dm_get_definition",file="probe.dm",line=3,column=24)
        assert macro["items"][0]["kind"]=="macro" and macro["items"][0]["location"]["line"]==1,macro
        native_status=call("dm_index_status")
        assert native_status["graphStarts"]==1 and native_status["workerStarts"]==0,native_status
        hover=call("dm_hover",file="probe.dm",line=5,column=17)
        assert hover["backend"]=="native" and hover["items"][0]["kind"]=="var",hover
        assert "declaredType" in hover["items"][0],hover
        field_id=definition["items"][0]["symbolId"]
        assert field_id and hover["items"][0]["symbolId"]==field_id,hover
        field_search=call("dm_search_symbols",query="var/probe_value")
        assert any(n["symbolId"]==field_id for n in field_search["items"]),field_search
        assert tree["vars"][0]["symbolId"]==field_id,tree
        doc_field=next(v for v in doc["items"] if v["kind"]=="var" and v["name"]=="probe_value" and v["location"]["line"]==3)
        assert doc_field["symbolId"]==field_id,doc
        doc_proc=next(v for v in doc["items"] if v["kind"]=="proc" and v["name"]=="probe_run")
        assert doc_proc["symbolId"]==probe_proc_tree["symbolId"],(doc_proc,probe_proc_tree)
        doc_type=next(v for v in doc["items"] if v["kind"]=="type" and v["name"]=="probe")
        assert doc_type["symbolId"]==tree["symbolId"],(doc_type,tree)
        var_context=call("dm_get_var_context",path="/datum/probe",name="probe_value",limit=100)
        assert var_context["symbolId"]==field_id and var_context["declaration"]["symbolId"]==field_id,var_context
        assert var_context["effective"]["symbolId"]==field_id,var_context
        assert all(v["symbolId"]==field_id for v in var_context["definitions"]["items"]),var_context
        var_list=call("dm_list_variables",path="/datum/probe",query="probe_value")
        assert next(v for v in var_list["variables"]["items"] if v["name"]=="probe_value")["symbolId"]==field_id,var_list
        type_context=call("dm_get_type_context",path="/datum/probe",limit=100)
        assert type_context["symbolId"]==tree["symbolId"] and type_context["revision"]==tree["revision"],type_context
        assert next(v for v in type_context["ancestry"] if v["path"]=="/datum/probe")["symbolId"]==tree["symbolId"],type_context
        context_members={v["name"]:v for v in type_context["members"]["items"]}
        assert context_members["probe_value"]["symbolId"]==field_id,type_context
        assert context_members["probe_run"]["symbolId"]==probe_proc_tree["symbolId"],type_context
        context_page=call("dm_get_type_context",path="/datum/probe",limit=1)
        assert context_page["members"]["nextOffset"]==1,context_page
        context_second=call("dm_get_type_context",path="/datum/probe",limit=1,offset=1,expectedRevision=context_page["revision"])
        assert context_second["members"]["items"]==type_context["members"]["items"][1:2],context_second
        stale_context=call("dm_get_type_context",path="/datum/probe",expectedRevision=type_context["revision"]+1)
        assert "error" in stale_context,stale_context
        subtypes=call("dm_find_subtypes",path="/datum/probe",limit=100)
        assert subtypes["symbolId"]==tree["symbolId"] and subtypes["revision"]==tree["revision"],subtypes
        assert len(subtypes["matches"]["items"])>=2 and all(v["symbolId"] for v in subtypes["matches"]["items"]),subtypes
        first_subtype=subtypes["matches"]["items"][0]
        first_subtype_tree=call("dm_get_type",path=first_subtype["path"],limit=1)
        assert first_subtype["symbolId"]==first_subtype_tree["symbolId"],(first_subtype,first_subtype_tree)
        subtype_page=call("dm_find_subtypes",path="/datum/probe",limit=1)
        assert subtype_page["matches"]["nextOffset"]==1,subtype_page
        subtype_second=call("dm_find_subtypes",path="/datum/probe",limit=1,offset=1,expectedRevision=subtype_page["revision"])
        assert subtype_second["matches"]["items"]==subtypes["matches"]["items"][1:2],subtype_second
        stale_subtypes=call("dm_find_subtypes",path="/datum/probe",expectedRevision=subtypes["revision"]+1)
        assert "error" in stale_subtypes,stale_subtypes
        overrides=call("dm_find_overrides",path="/datum/probe",name="probe_run",limit=100)
        assert overrides["symbolId"]==tree["symbolId"] and overrides["revision"]==tree["revision"],overrides
        override=next(v for v in overrides["matches"]["items"] if v["owner"]=="/datum/probe/child_a")
        child_tree=call("dm_get_type",path="/datum/probe/child_a",limit=100)
        child_proc=next(v for v in child_tree["procs"] if v["name"]=="probe_run" and v["definitionIndex"]==override["definitionIndex"])
        assert override["symbolId"]==child_proc["symbolId"],(override,child_proc)
        stale_overrides=call("dm_find_overrides",path="/datum/probe",name="probe_run",expectedRevision=overrides["revision"]+1)
        assert "error" in stale_overrides,stale_overrides
        handle=definition["items"][0]["symbolHandle"]
        handle_refs=call("dm_find_symbol_references",symbolHandle=handle,expectedRevision=definition["revision"],referenceFiles=["other.dm"])
        assert handle_refs["symbol"]["symbolId"]==field_id and handle_refs["total"]==2,handle_refs
        invalid_handle=json.loads(handle)
        invalid_handle["symbolId"]="wrong"
        invalid=call("dm_find_symbol_references",symbolHandle=json.dumps(invalid_handle),expectedRevision=definition["revision"])
        assert "error" in invalid,invalid
        stale_handle=call("dm_find_symbol_references",symbolHandle=handle,expectedRevision=definition["revision"]+1)
        assert "error" in stale_handle,stale_handle
        source=(root/"probe.dm").read_text(encoding="utf-8").splitlines()
        line=next(i for i,v in enumerate(source,1) if "return src.probe_run()" in v)
        column=source[line-1].index("probe_run")+2
        proc_hover=call("dm_hover",file="probe.dm",line=line,column=column)
        assert proc_hover["items"][0]["name"]=="probe_run" and "parameters" in proc_hover["items"][0],proc_hover
        proc_symbol_id=proc_hover["items"][0]["symbolId"]
        assert proc_symbol_id==probe_proc_tree["symbolId"],(proc_hover,probe_proc_tree)
        proc_context=call("dm_get_proc_context",path="/datum/probe",name="probe_run",limit=100)
        assert proc_context["symbolId"]==proc_symbol_id and proc_context["revision"]==tree["revision"],proc_context
        assert proc_context["implementations"]["items"][0]["symbolId"]==proc_symbol_id,proc_context
        scope_context=call("dm_get_proc_context",path="/datum/probe",name="scope_probe",limit=100)
        scope_param=scope_context["implementations"]["items"][0]["parameters"][0]
        assert scope_param["symbolId"],scope_context
        stale_proc_context=call("dm_get_proc_context",path="/datum/probe",name="probe_run",expectedRevision=tree["revision"]+1)
        assert "error" in stale_proc_context,stale_proc_context
        implementations=call("dm_find_implementations",file="probe.dm",line=line,column=column)
        assert implementations["status"]=="dispatch_candidates" and implementations["total"]>=2,implementations
        assert any(v["target"]["owner"]=="/datum/probe/child_a" for v in implementations["items"]),implementations
        references=call("dm_find_references",file="probe.dm",line=line,column=column)
        assert references["status"]=="call_sites" and references["total"]>=1 and not references["complete"],references
        macro_refs=call("dm_find_references",file="probe.dm",line=3,column=24)
        assert macro_refs["status"]=="macro_uses" and macro_refs["total"]==1,macro_refs
        second_macro_line=next(i for i,v in enumerate(source,1) if "child_b_value = PROBE_MACRO" in v)
        second_macro_col=source[second_macro_line-1].index("PROBE_MACRO")+2
        second_macro=call("dm_find_references",file="probe.dm",line=second_macro_line,column=second_macro_col)
        assert second_macro["status"]=="macro_uses" and second_macro["total"]==1,second_macro
        assert macro_refs["symbol"]["location"]!=second_macro["symbol"]["location"],second_macro
        assert macro_refs["symbol"]["symbolId"]!=second_macro["symbol"]["symbolId"],second_macro
        macro_def_row=next(v for v in doc["items"] if v["kind"]=="macro" and v["name"]=="PROBE_MACRO" and v["location"]["line"]==1)
        assert macro_def_row["symbolId"]==macro_refs["symbol"]["symbolId"],(macro_def_row,macro_refs)
        macro_history=call("dm_get_macro",name="PROBE_MACRO",limit=100)
        assert macro_history["revision"]==tree["revision"],macro_history
        assert any(d["symbolId"]==macro_refs["symbol"]["symbolId"] for d in macro_history["definitions"]["items"]),macro_history
        macro_uses=call("dm_find_macro_uses",name="PROBE_MACRO",limit=100)
        assert macro_uses["revision"]==tree["revision"] and all(v["definitionSymbolId"] for v in macro_uses["uses"]["items"]),macro_uses
        macro_page=call("dm_get_macro",name="PROBE_MACRO",limit=1)
        assert macro_page["definitions"]["nextOffset"]==1,macro_page
        macro_second=call("dm_get_macro",name="PROBE_MACRO",limit=1,offset=1,expectedRevision=macro_page["revision"])
        assert len(macro_second["definitions"]["items"])==1,macro_second
        for tool,args in (("dm_preprocessor_info",{}),("dm_find_macros",{"query":"PROBE_MACRO"}),
                          ("dm_get_macro",{"name":"PROBE_MACRO"}),("dm_find_macro_uses",{"name":"PROBE_MACRO"}),
                          ("dm_get_includes",{}),("dm_get_callees",{"path":"/datum/probe","name":"invoke_probe"}),
                          ("dm_get_callers",{"path":"/datum/probe","name":"probe_run"}),
                          ("dm_get_call_graph",{"path":"/datum/probe","name":"invoke_probe"}),
                          ("dm_get_change_impact",{"path":"/datum/probe","name":"probe_run"}),
                          ("dm_get_dispatch_targets",{"path":"/datum/probe","name":"probe_run"}),
                          ("dm_get_virtual_callers",{"path":"/datum/probe/child_a","name":"probe_run"})):
            response=call(tool,**args)
            assert response["revision"]==tree["revision"],(tool,response)
            stale_response=call(tool,**args,expectedRevision=response["revision"]+1)
            assert "error" in stale_response and stale_response.get("revision")==response["revision"],(tool,stale_response)
        callees=call("dm_get_callees",path="/datum/probe",name="invoke_probe",limit=100)
        assert callees["procedure"]["symbolId"]==invoke_tree["symbolId"],callees
        probe_call=next(v for v in callees["calls"]["items"] if v["name"]=="probe_run")
        assert probe_call["source"]["symbolId"]==invoke_tree["symbolId"],callees
        assert probe_call["target"]["symbolId"]==probe_proc_tree["symbolId"],callees
        callers=call("dm_get_callers",path="/datum/probe",name="probe_run",limit=100)
        assert callers["procedure"]["symbolId"]==probe_proc_tree["symbolId"],callers
        caller_row=next(v for v in callers["calls"]["items"] if v["source"]["name"]=="invoke_probe")
        assert caller_row["source"]["symbolId"]==invoke_tree["symbolId"],callers
        call_graph=call("dm_get_call_graph",path="/datum/probe",name="invoke_probe",limit=100)
        assert call_graph["procedure"]["symbolId"]==invoke_tree["symbolId"],call_graph
        assert all(v["symbolId"] for v in call_graph["nodes"]),call_graph
        impact=call("dm_get_change_impact",path="/datum/probe",name="probe_run",limit=100)
        assert impact["procedure"]["symbolId"]==probe_proc_tree["symbolId"],impact
        assert all(v["procedure"]["symbolId"] for v in impact["impact"]["affected"]),impact
        dispatch=call("dm_get_dispatch_targets",path="/datum/probe",name="probe_run",limit=100)
        assert dispatch["staticTarget"]["symbolId"]==probe_proc_tree["symbolId"],dispatch
        assert all(v["target"]["symbolId"] for v in dispatch["targets"]["items"]),dispatch
        parent_line=next(i for i,v in enumerate(source,1) if "return ..()" in v)
        parent_col=source[parent_line-1].index("..")+1
        parent_target=call("dm_find_implementations",file="probe.dm",line=parent_line,column=parent_col)
        assert parent_target["status"]=="explicit_parent" and parent_target["total"]==1,parent_target
        field=call("dm_find_references",file="probe.dm",line=5,column=17)
        assert field["status"]=="scoped_symbol_uses" and field["total"]==1 and not field["complete"],field
        field_identity=call("dm_find_references",file="probe.dm",line=5,column=17,expectedRevision=field["revision"],expectedSymbolId=field_id)
        assert field_identity["items"]==field["items"],field_identity
        wrong_field_identity=call("dm_find_references",file="probe.dm",line=5,column=17,expectedRevision=field["revision"],expectedSymbolId=tree["symbolId"])
        assert "error" in wrong_field_identity,wrong_field_identity
        cross=call("dm_find_references",file="probe.dm",line=5,column=17,referenceFiles=["other.dm"])
        assert cross["total"]==2 and cross["scannedFiles"]==2,cross
        # Both selected files have resolved shards from the handle lookup.
        # Neither the source nor the additional file needs annotation loading
        # during this reference scan. The source anchor was resolved before it.
        assert cross["annotationFreeFiles"]==2 and cross["referenceScanAnnotationLoads"]==0,cross
        assert cross["items"]==handle_refs["items"],cross
        skipped=call("dm_find_references",file="probe.dm",line=5,column=17,referenceFiles=["other.dm","inactive.dm"])
        assert skipped["total"]==2 and len(skipped["skippedFiles"])==1 and not skipped["complete"],skipped
        assert any(Path(v["location"]["file"]).name=="other.dm" and v["location"]["line"]==2 for v in cross["items"]),cross
        assert not any(Path(v["location"]["file"]).name=="other.dm" and v["location"]["line"]==6 for v in cross["items"]),cross
        def at(needle,token,**kwargs):
            number=next(i for i,v in enumerate(source,1) if needle in v)
            col=source[number-1].index(token)+2
            return call("dm_find_references",file="probe.dm",line=number,column=col,**kwargs)
        local=at("local_value += amount","local_value")
        assert local["symbol"]["kind"]=="local" and local["total"]==2,local
        parameter=at("local_value += amount","amount")
        assert parameter["symbol"]["kind"]=="parameter" and parameter["total"]==2,parameter
        assert scope_param["symbolId"]==parameter["symbol"]["symbolId"],(scope_param,parameter)
        types=at("return /datum/probe","/datum/probe",referenceFiles=["other.dm"],limit=1)
        assert types["symbol"]["kind"]=="type" and types["total"]>=2 and types["nextOffset"]==1,types
        second=at("return /datum/probe","/datum/probe",referenceFiles=["other.dm"],offset=1,limit=1,expectedRevision=types["revision"])
        assert second["items"][0]["location"]!=types["items"][0]["location"],second
        native_status=call("dm_index_status")
        assert native_status["graphStarts"]==1 and native_status["workerStarts"]==0,native_status
        qualified_source=(root/"other.dm").read_text(encoding="utf-8").splitlines()
        def qualified_at(needle,tool,**kwargs):
            number=next(i for i,v in enumerate(qualified_source,1) if needle in v)
            col=qualified_source[number-1].index("::static_probe_value")+4
            return call(tool,file="other.dm",line=number,column=col,**kwargs)
        qualified=qualified_at("return /datum/static_reference_probe::","dm_get_definition")
        assert qualified["items"][0]["kind"]=="var" and qualified["items"][0]["resolution"]=="absolute_type_field",qualified
        qualified_hover=qualified_at("return /datum/static_reference_probe/child::","dm_hover")
        assert qualified_hover["items"][0]["declarationLocation"]==qualified["items"][0]["declarationLocation"],qualified_hover
        qualified_refs=qualified_at("return /datum/static_reference_probe::","dm_find_references")
        assert qualified_refs["status"]=="scoped_symbol_uses" and qualified_refs["total"]==2,qualified_refs
        assert all(v["resolution"]=="absolute_type_field" for v in qualified_refs["items"]),qualified_refs
        chain_source=(root/"other.dm").read_text(encoding="utf-8").splitlines()
        def chain_at(needle,token,tool="dm_get_definition",**kwargs):
            number=next(i for i,v in enumerate(chain_source,1) if needle in v)
            col=chain_source[number-1].index(token)+2
            return call(tool,file="other.dm",line=number,column=col,**kwargs)
        for expression in ("return src.middle.leaf.chain_value","return input.leaf.chain_value",
                           "return local_middle.leaf.chain_value","return src.middle?.leaf.chain_value"):
            definition=chain_at(expression,"chain_value")
            assert definition["items"][0]["owner"]=="/datum/chain_leaf",definition
            assert definition["items"][0]["receiverType"]=="/datum/chain_leaf",definition
        chained_proc=chain_at("return src.middle.leaf.chain_action()","chain_action","dm_hover")
        assert chained_proc["items"][0]["owner"]=="/datum/chain_leaf",chained_proc
        for expression in ("return src.middle:leaf.chain_value","return middle.leaf.chain_value"):
            negative=chain_at(expression,"chain_value")
            assert negative["status"]=="unresolved" and not negative["items"],negative
        chain_refs=chain_at("return src.middle.leaf.chain_value","chain_value","dm_find_references")
        assert chain_refs["total"]==5 and chain_refs["unresolvedCandidates"]>=2,chain_refs
        # Resolve macro definitions directly, retaining historical identity.
        macro_decl=call("dm_find_references",file="probe.dm",line=1,column=10)
        assert macro_decl["symbol"]["resolution"]=="macro_declaration",macro_decl
        assert macro_decl["total"]==1 and macro_decl["symbol"]["location"]==macro_refs["symbol"]["location"],macro_decl
        origin=call("dm_get_source_origin",file="probe.dm",line=3,startColumn=24,endColumnExclusive=25)
        assert origin["status"]=="macro_overlap_observed" and not origin["preprocessorOriginVerified"],origin
        assert any(m["kind"]=="macro_use" and m["name"]=="PROBE_MACRO" and m["definition"]["line"]==1 for m in origin["macroOverlaps"]),origin
        assert origin["sha256"]==hashlib.sha256((root/"probe.dm").read_bytes()).hexdigest(),origin
        second_origin=call("dm_get_source_origin",file="probe.dm",line=second_macro_line,startColumn=second_macro_col,endColumnExclusive=second_macro_col+1,expectedRevision=origin["revision"])
        assert second_origin["status"]=="macro_overlap_observed",second_origin
        assert second_origin["macroOverlaps"][0]["definition"]!=origin["macroOverlaps"][0]["definition"],second_origin
        direct_origin=call("dm_get_source_origin",file="probe.dm",line=2,startColumn=1,endColumnExclusive=7,expectedRevision=origin["revision"])
        assert direct_origin["status"]=="no_macro_overlap_observed" and not direct_origin["macroOverlaps"] and not direct_origin["complete"],direct_origin
        batch_origin=call("dm_get_source_origins",file="probe.dm",ranges=[[3,24,25],[2,1,7],[second_macro_line,second_macro_col,second_macro_col+1],[3,24,25]],expectedRevision=origin["revision"])
        assert batch_origin["returned"]==4 and not batch_origin["complete"] and batch_origin["revision"]==origin["revision"],batch_origin
        assert batch_origin["sha256"]==origin["sha256"],batch_origin
        for row,single in zip(batch_origin["items"],[origin,direct_origin,second_origin,origin]):
            assert row=={k:v for k,v in single.items() if k not in ("file","revision","backend","locationFormat","parseErrors","partial","lastAnnotationLoad")},(row,single)
        invalid_origin=call("dm_get_source_origins",file="probe.dm",ranges=[[3,24,25],[999999,1,2]],expectedRevision=origin["revision"])
        assert "error" in invalid_origin and "items" not in invalid_origin,invalid_origin
        stale_origin=call("dm_get_source_origins",file="probe.dm",ranges=[[3,24,25]],expectedRevision=origin["revision"]+1)
        assert "error" in stale_origin and "items" not in stale_origin,stale_origin
        origin_lines=(root/"other.dm").read_text(encoding="utf-8").splitlines()
        invocation_line=next(i for i,v in enumerate(origin_lines,1) if "return ORIGIN_WRAP(" in v)
        invocation_text=origin_lines[invocation_line-1]
        argument_col=invocation_text.index("22")+1
        argument_origin=call("dm_get_source_origin",file="other.dm",line=invocation_line,startColumn=argument_col,endColumnExclusive=argument_col+2,expectedRevision=origin["revision"])
        assert any(row["name"]=="ORIGIN_WRAP" and row["argumentIndex"]==1 and row["argumentText"]=="(22+3)" and not row["expansionVerified"] for row in argument_origin["macroArgumentOverlaps"]),argument_origin
        matched_argument=next(row for row in argument_origin["macroArgumentOverlaps"] if row["name"]=="ORIGIN_WRAP" and row["argumentIndex"]==1)
        parameter=matched_argument["parameterEvidence"]
        assert parameter["status"]=="historical_parameter_candidate" and parameter["parameterName"]=="b" and parameter["parameterIndex"]==1,parameter
        assert parameter["replacementUsage"]=={"identifierOccurrences":2,"stringifyAdjacent":0,"tokenPasteAdjacent":0},parameter
        redefined_line=next(i for i,v in enumerate(origin_lines,1) if "return ORIGIN_WRAP(44,55)" in v)
        redefined_col=origin_lines[redefined_line-1].index("44")+1
        redefined_origin=call("dm_get_source_origin",file="other.dm",line=redefined_line,startColumn=redefined_col,endColumnExclusive=redefined_col+2,expectedRevision=origin["revision"])
        redefined_argument=next(row for row in redefined_origin["macroArgumentOverlaps"] if row["name"]=="ORIGIN_WRAP" and row["argumentIndex"]==0)
        assert redefined_argument["definition"]!=matched_argument["definition"],redefined_argument
        parameter=redefined_argument["parameterEvidence"]
        assert parameter["parameterName"]=="left" and parameter["replacementUsage"]["identifierOccurrences"]==2,parameter
        bracket_line=next(i for i,v in enumerate(origin_lines,1) if "return ORIGIN_BRACKET(" in v)
        bracket_text=origin_lines[bracket_line-1]
        bracket_origin=call("dm_get_source_origin",file="other.dm",line=bracket_line,
            startColumn=bracket_text.index("ORIGIN_BRACKET")+1,endColumnExclusive=len(bracket_text)+1,
            expectedRevision=origin["revision"])
        bracket_arguments=[row for row in bracket_origin["macroArgumentOverlaps"] if row["name"]=="ORIGIN_BRACKET"]
        assert [row["argumentIndex"] for row in bracket_arguments]==[0,1,2],bracket_origin
        assert [row["argumentText"] for row in bracket_arguments]==["[1","2]","3"],bracket_origin
        assert all(row["parameterEvidence"]["status"]=="historical_parameter_candidate" for row in bracket_arguments),bracket_origin
        assert [row["parameterEvidence"]["parameterName"] for row in bracket_arguments]==["a","b","c"],bracket_origin
        stringify=call("dm_get_macro",name="ORIGIN_STRINGIFY")["definitions"]["items"][0]
        assert stringify["parameterUsage"][0]["stringifyAdjacent"]==1 and not stringify["parameterUsageScanLimited"],stringify
        paste=call("dm_get_macro",name="ORIGIN_PASTE")["definitions"]["items"][0]
        assert [p["tokenPasteAdjacent"] for p in paste["parameterUsage"]]==[1,1],paste
        graph=call("dm_get_macro_dependencies",name="ORIGIN_GRAPH_ROOT",maxDepth=2,limit=1)
        assert not graph["expansionVerified"] and graph["dependencies"]["total"]==2,graph
        assert graph["dependencies"]["items"][0]["witness"]==["ORIGIN_GRAPH_ROOT","ORIGIN_GRAPH_MIDDLE"],graph
        graph_page=call("dm_get_macro_dependencies",name="ORIGIN_GRAPH_ROOT",maxDepth=2,limit=1,offset=1,expectedRevision=graph["revision"])
        assert graph_page["dependencies"]["items"][0]["witness"]==["ORIGIN_GRAPH_ROOT","ORIGIN_GRAPH_MIDDLE","ORIGIN_GRAPH_LEAF"],graph_page
        edges=graph_page["dependencies"]["items"][0]["witnessEdges"]
        assert [(e["from"],e["to"]) for e in edges]==[("ORIGIN_GRAPH_ROOT","ORIGIN_GRAPH_MIDDLE"),("ORIGIN_GRAPH_MIDDLE","ORIGIN_GRAPH_LEAF")],edges
        for edge in edges:
            assert not edge["targetDefinitionResolved"] and edge["historicalTokenOccurrences"]==1,edge
            assert origin_lines[edge["sourceDefinitionSample"]["line"]-1].startswith("#define "+edge["from"]),edge
        shallow=call("dm_get_macro_dependencies",name="ORIGIN_GRAPH_ROOT",maxDepth=1)
        assert shallow["depthBoundary"] and shallow["dependencies"]["total"]==1,shallow
        reverse_graph=call("dm_get_macro_dependencies",name="ORIGIN_GRAPH_LEAF",direction="incoming",maxDepth=2)
        assert {row["name"] for row in reverse_graph["dependencies"]["items"]}=={"ORIGIN_GRAPH_MIDDLE","ORIGIN_GRAPH_ROOT"},reverse_graph
        impact=call("dm_get_macro_dependencies",name="ORIGIN_GRAPH_LEAF",direction="incoming",maxDepth=2,includeUseFiles=True)
        assert not impact["useFileImpact"]["complete"] and not impact["useFileImpact"]["scanLimited"],impact
        impact_file=next(row for row in impact["useFileImpact"]["files"]["items"] if row["file"].endswith("/other.dm"))
        assert impact_file["rootNameUseAnnotations"]==1 and impact_file["candidateDependentUseAnnotations"]==1,impact_file
        assert set(impact_file["macroNameSample"])=={"ORIGIN_GRAPH_LEAF","ORIGIN_GRAPH_ROOT"},impact_file
        reverse_edges=next(row for row in impact["dependencies"]["items"] if row["name"]=="ORIGIN_GRAPH_ROOT")["witnessEdges"]
        assert [(e["from"],e["to"]) for e in reverse_edges]==[("ORIGIN_GRAPH_MIDDLE","ORIGIN_GRAPH_LEAF"),("ORIGIN_GRAPH_ROOT","ORIGIN_GRAPH_MIDDLE")],reverse_edges
        cycle=call("dm_get_macro_dependencies",name="ORIGIN_GRAPH_CYCLE_A",maxDepth=2)
        assert cycle["rootCycleWitness"]==["ORIGIN_GRAPH_CYCLE_A","ORIGIN_GRAPH_CYCLE_B","ORIGIN_GRAPH_CYCLE_A"] and not cycle["expansionVerified"],cycle
        stale_graph=call("dm_get_macro_dependencies",name="ORIGIN_GRAPH_ROOT",expectedRevision=graph["revision"]+1)
        assert "error" in stale_graph,stale_graph
        first_argument_col=invocation_text.index("11")+1
        first_argument_origin=call("dm_get_source_origin",file="other.dm",line=invocation_line,startColumn=first_argument_col,endColumnExclusive=first_argument_col+2,expectedRevision=origin["revision"])
        assert any(row["name"]=="ORIGIN_WRAP" and row["argumentIndex"]==0 and row["argumentText"]=="11" for row in first_argument_origin["macroArgumentOverlaps"]),first_argument_origin
        prefix_origin=call("dm_get_source_origin",file="other.dm",line=invocation_line,startColumn=5,endColumnExclusive=11,expectedRevision=origin["revision"])
        assert not prefix_origin["macroArgumentOverlaps"],prefix_origin
        proc_decl=call("dm_find_references",file="probe.dm",line=4,column=12)
        assert proc_decl["symbol"]["kind"]=="proc" and proc_decl["symbol"]["resolution"]=="procedure_declaration",proc_decl
        assert proc_decl["total"]==references["total"],proc_decl
        assert proc_decl["symbol"]["symbolId"]==references["symbol"]["symbolId"],proc_decl
        proc_search=call("dm_search_symbols",query="proc/probe_run")
        assert any(n["symbolId"]==proc_decl["symbol"]["symbolId"] for n in proc_search["items"]),proc_search
        field_decl=call("dm_find_references",file="probe.dm",line=3,column=12,referenceFiles=["other.dm"])
        assert field_decl["symbol"]["kind"]=="var" and field_decl["symbol"]["resolution"]=="field_declaration",field_decl
        assert field_decl["total"]==cross["total"],field_decl
        assert field_decl["symbol"]["symbolId"]==cross["symbol"]["symbolId"]==field_id,field_decl
        # The source position anchors identity but does not force the source
        # file into every batch. File and result pagination are independent.
        first_batch=call("dm_find_references",file="probe.dm",line=5,column=17,projectFileOffset=0,projectFileLimit=1)
        assert first_batch["scope"]=="project_file_batch" and first_batch["projectFiles"]["total"]==2,first_batch
        assert first_batch["projectFiles"]["nextOffset"]==1 and first_batch["scannedFiles"]==1,first_batch
        second_batch=call("dm_find_references",file="probe.dm",line=5,column=17,projectFileOffset=1,projectFileLimit=1,expectedRevision=first_batch["revision"])
        assert second_batch["projectFiles"]["nextOffset"] is None and second_batch["scannedFiles"]==1,second_batch
        assert first_batch["total"]+second_batch["total"]==cross["total"],(first_batch,second_batch)
        assert first_batch["projectFiles"]["files"]!=second_batch["projectFiles"]["files"],(first_batch,second_batch)
        # Access modes are conservative and counts describe the entire batch.
        assert local["accessCounts"]=={"read":1,"write":0,"read_write":1,"unknown":0},local
        assert {v["access"] for v in local["items"]}=={"read","read_write"},local
        # A separate query key avoids the host's exact-request cache.
        cached_first=at("local_value += amount","local_value",limit=1)
        cached_second=at("local_value += amount","local_value",limit=1,offset=1,
                         expectedRevision=cached_first["revision"])
        assert cached_first["total"]==cached_second["total"]==2,(cached_first,cached_second)
        assert cached_second["referenceCache"]["hit"] and cached_second["referenceCache"]["retained"],cached_second
        assert cached_first["items"][0]["location"]!=cached_second["items"][0]["location"],cached_second
        local_decl_line=next(i for i,v in enumerate(source,1) if "var/local_value = amount" in v)
        local_decl=call("dm_find_references",file="probe.dm",line=local_decl_line,column=source[local_decl_line-1].index("local_value")+2)
        assert local_decl["symbol"]["resolution"]=="local_declaration" and local_decl["total"]==local["total"],local_decl
        assert local_decl["symbol"]["symbolId"]==local["symbol"]["symbolId"],local_decl
        local_handle=call("dm_find_symbol_references",symbolHandle=local_decl["symbol"]["symbolHandle"],expectedRevision=local_decl["revision"])
        assert local_handle["symbol"]["symbolId"]==local["symbol"]["symbolId"] and local_handle["total"]==local["total"],local_handle
        access_result=chain_at("var/access_value = 0","access_value","dm_find_references")
        assert access_result.get("status")=="scoped_symbol_uses",access_result
        assert access_result.get("accessCounts")=={"read":3,"write":2,"read_write":2,"unknown":0},access_result
        assert not access_result["accessScanTruncated"],access_result
        # The last procedure ends at physical EOF. Its final use must resolve
        # to the same declaration as the earlier anchor.
        eof_result=chain_at("return access_value * 2","access_value","dm_find_references")
        assert eof_result.get("status")=="scoped_symbol_uses",eof_result
        assert eof_result.get("accessCounts")==access_result["accessCounts"],eof_result
        assert eof_result["symbol"]["declarationLocation"]==access_result["symbol"]["declarationLocation"],eof_result
        # Different symbols in the same file reuse the same AST shard.
        reused=chain_at("return src.middle.leaf.chain_value","chain_value","dm_find_references",limit=4)
        assert reused["accessIndex"]["builds"]==eof_result["accessIndex"]["builds"],reused
        assert reused["accessIndex"]["hits"]==eof_result["accessIndex"]["hits"],reused
        assert reused["annotationFreeFiles"]==1 and reused["referenceScanAnnotationLoads"]==0,reused
        # Same file, distinct symbol: the resolved inverted shard is reused,
        # not just the previous one-symbol result page or AST access cache.
        assert reused["indexedFiles"]==1 and reused["fallbackFiles"]==0,reused
        assert reused["semanticReferenceIndex"]["builds"]==eof_result["semanticReferenceIndex"]["builds"],reused
        assert reused["semanticReferenceIndex"]["hits"]>eof_result["semanticReferenceIndex"]["hits"],reused
        assert reused["total"]==chain_refs["total"],reused
        assert reused["unresolvedCandidates"]==chain_refs["unresolvedCandidates"],reused
        assert reused["items"]==chain_refs["items"][:4],reused
        assert reused["semanticReferenceIndex"]["candidates"]<=reused["semanticReferenceIndex"]["maxCandidates"],reused
        assert reused["semanticReferenceIndex"]["stringBytes"]<=reused["semanticReferenceIndex"]["maxStringBytes"],reused
        flow=call("dm_get_data_flow",path="/datum/probe",name="scope_probe")
        assert flow["hasBody"] and flow["events"]["total"]==3 and not flow["complete"],flow
        init,assignment,ret=flow["events"]["items"]
        assert init["kind"]=="initializer" and init["destination"]=="local_value" and init["inputs"]==["amount"],init
        assert assignment["kind"]=="assignment" and assignment["operator"]=="+=" and assignment["inputs"]==["amount","local_value"],assignment
        assert ret["kind"]=="return" and ret["inputs"]==["local_value"],ret
        flow_next=call("dm_get_data_flow",path="/datum/probe",name="scope_probe",offset=1,limit=1,expectedRevision=flow["revision"])
        assert flow_next["events"]["items"]==[assignment],flow_next
        cfg=call("dm_get_control_flow",path="/",name="cfg_probe",limit=100)
        assert cfg["hasBody"] and cfg["allStatementKindsModeled"] and not cfg["complete"],cfg
        assert cfg["semanticIrVersion"]==1 and cfg["executionDomains"][0]["kind"]=="synchronous_root",cfg
        assert cfg["executionDomains"][0]["entry"]==0 and cfg["executionDomains"][0]["exit"]==1,cfg
        assert cfg["procedure"]["symbolId"] and cfg["procedure"]["owner"]=="/" and cfg["procedure"]["name"]=="cfg_probe",cfg
        nodes={v["id"]:v for v in cfg["nodes"]["items"]}
        assert len(nodes)==cfg["nodes"]["total"],cfg
        assert all(n["domainId"]==0 and "lexicalScopeId" in n for n in nodes.values()),cfg
        assert all(e["target"] in nodes for n in nodes.values() for e in n["successors"]),cfg
        loop=next(n for n in nodes.values() if n["kind"]=="loop_condition")
        assert {e["kind"] for e in loop["successors"]}=={"true","false"},loop
        assert next(n for n in nodes.values() if n["kind"]=="continue")["successors"]==[{"target":loop["id"],"kind":"continue"}],cfg
        assert next(n for n in nodes.values() if n["kind"]=="break")["successors"]==[{"target":next(e["target"] for e in loop["successors"] if e["kind"]=="false"),"kind":"break"}],cfg
        assert all(n["successors"]==[{"target":cfg["exit"],"kind":"return"}] for n in nodes.values() if n["kind"]=="return"),cfg
        assert any(n["kind"]=="expression" and not n["reachableInGraph"] for n in nodes.values()),cfg
        scope_for_cfg=call("dm_get_control_flow",path="/",name="review_ir_scope_for",limit=100)
        scope_for_nodes={v["id"]:v for v in scope_for_cfg["nodes"]["items"]}
        scope_for_outer=next(v["lexicalScopeId"] for v in scope_for_nodes.values() if v["kind"]=="return")
        scope_for_init=next(v for v in scope_for_nodes.values() if v["kind"]=="declaration" and v["declaredName"]=="i")
        scope_for_condition=next(v for v in scope_for_nodes.values() if v["kind"]=="for_condition")
        scope_for_body=next(v for v in scope_for_nodes.values() if v["kind"]=="declaration" and v["declaredName"]=="body_local")
        assert scope_for_init["lexicalScopeId"] not in (None,scope_for_outer),scope_for_cfg
        assert scope_for_condition["lexicalScopeId"]==scope_for_init["lexicalScopeId"],scope_for_cfg
        assert scope_for_body["lexicalScopeId"] not in (None,scope_for_outer,scope_for_init["lexicalScopeId"]),scope_for_cfg
        scope_iter_cfg=call("dm_get_control_flow",path="/",name="review_ir_scope_iter",limit=100)
        scope_iter_nodes={v["id"]:v for v in scope_iter_cfg["nodes"]["items"]}
        scope_iter_outer=next(v["lexicalScopeId"] for v in scope_iter_nodes.values() if v["kind"]=="return")
        scope_iter_input=next(v for v in scope_iter_nodes.values() if v["kind"]=="iterator_input")
        scope_iter_binding=next(v for v in scope_iter_nodes.values() if v["kind"]=="iterator_binding" and v["declaredName"]=="item")
        scope_iter_header=next(v for v in scope_iter_nodes.values() if v["kind"]=="iterator_next")
        scope_iter_body=next(v for v in scope_iter_nodes.values() if v["kind"]=="declaration" and v["declaredName"]=="iter_body")
        assert scope_iter_input["lexicalScopeId"]==scope_iter_outer,scope_iter_cfg
        assert scope_iter_binding["lexicalScopeId"] not in (None,scope_iter_outer),scope_iter_cfg
        assert scope_iter_header["lexicalScopeId"]==scope_iter_binding["lexicalScopeId"],scope_iter_cfg
        assert scope_iter_body["lexicalScopeId"] not in (None,scope_iter_outer,scope_iter_binding["lexicalScopeId"]),scope_iter_cfg
        scope_catch_cfg=call("dm_get_control_flow",path="/",name="review_ir_scope_catch",limit=100)
        scope_catch_nodes={v["id"]:v for v in scope_catch_cfg["nodes"]["items"]}
        scope_catch_outer=next(v["lexicalScopeId"] for v in scope_catch_nodes.values() if v["kind"]=="return")
        scope_catch_binding=next(v for v in scope_catch_nodes.values() if v["kind"]=="catch_binding" and v["declaredName"]=="e")
        scope_catch_body=next(v for v in scope_catch_nodes.values() if v["kind"]=="declaration" and v["declaredName"]=="catch_body")
        assert scope_catch_binding["lexicalScopeId"] not in (None,scope_catch_outer),scope_catch_cfg
        assert scope_catch_body["lexicalScopeId"] not in (None,scope_catch_outer,scope_catch_binding["lexicalScopeId"]),scope_catch_cfg
        cfg_page=call("dm_get_control_flow",path="/",name="cfg_probe",offset=1,limit=1,expectedRevision=cfg["revision"])
        assert cfg_page["nodes"]["items"]==cfg["nodes"]["items"][1:2],cfg_page
        opaque=call("dm_get_control_flow",path="/",name="cfg_opaque")
        assert not opaque["allStatementKindsModeled"] and "spawn" in opaque["unsupportedConstructs"],opaque
        assert any(e["target"]==opaque["unknown"] for n in opaque["nodes"]["items"] for e in n["successors"]),opaque
        switch_cfg=call("dm_get_control_flow",path="/",name="cfg_switch",limit=100)
        assert switch_cfg["hasBody"] and switch_cfg["allStatementKindsModeled"] and not switch_cfg["unsupportedConstructs"],switch_cfg
        switch_nodes={v["id"]:v for v in switch_cfg["nodes"]["items"]}
        switch_inputs=[v for v in switch_nodes.values() if v["kind"]=="switch_input"]
        switch_cases=[v for v in switch_nodes.values() if v["kind"]=="switch_case"]
        assert len(switch_inputs)==1 and len(switch_cases)==3,switch_cfg
        assert not any(e["target"]==switch_cfg["unknown"] for n in switch_nodes.values() for e in n["successors"]),switch_cfg
        assert all({e["kind"] for e in c["successors"]}=={"match","no_match"} for c in switch_cases),switch_cfg
        dispatch=switch_inputs[0]["successors"]
        assert len(dispatch)==1 and dispatch[0]["kind"]=="dispatch" and switch_nodes[dispatch[0]["target"]]["kind"]=="switch_case",switch_cfg
        chain=[dispatch[0]["target"]]
        for _ in range(3):
            assert switch_nodes[chain[-1]]["kind"]=="switch_case",switch_cfg
            chain.append(next(e["target"] for e in switch_nodes[chain[-1]]["successors"] if e["kind"]=="no_match"))
        assert {c["id"] for c in switch_cases}==set(chain[:3]),switch_cfg
        case_lines=[switch_nodes[c]["location"]["line"] for c in chain[:3]]
        assert case_lines==sorted(case_lines),switch_cfg
        switch_return=next(v for v in switch_nodes.values() if v["kind"]=="return")
        default_entry=switch_nodes[chain[-1]]
        assert default_entry["kind"]=="expression" and default_entry["id"] not in {c["id"] for c in switch_cases},switch_cfg
        assert any(e["target"]==switch_return["id"] for e in default_entry["successors"]),switch_cfg
        for c in switch_cases:
            matched=next(e["target"] for e in c["successors"] if e["kind"]=="match")
            assert switch_nodes[matched]["kind"]=="expression" and any(e["target"]==switch_return["id"] for e in switch_nodes[matched]["successors"]),switch_cfg
        switch_loop_cfg=call("dm_get_control_flow",path="/",name="cfg_switch_loop",limit=100)
        assert switch_loop_cfg["allStatementKindsModeled"] and not switch_loop_cfg["unsupportedConstructs"],switch_loop_cfg
        switch_loop_nodes={v["id"]:v for v in switch_loop_cfg["nodes"]["items"]}
        switch_loop=next(v for v in switch_loop_nodes.values() if v["kind"]=="loop_condition")
        switch_exit=next(e["target"] for e in switch_loop["successors"] if e["kind"]=="false")
        switch_break=next(v for v in switch_loop_nodes.values() if v["kind"]=="break")
        switch_continue=next(v for v in switch_loop_nodes.values() if v["kind"]=="continue")
        assert switch_break["successors"]==[{"target":switch_exit,"kind":"break"}],switch_loop_cfg
        assert switch_continue["successors"]==[{"target":switch_loop["id"],"kind":"continue"}],switch_loop_cfg
        for_cfg=call("dm_get_control_flow",path="/",name="cfg_for_loops",limit=100)
        assert for_cfg["allStatementKindsModeled"] and not for_cfg["unsupportedConstructs"],for_cfg
        for_nodes={v["id"]:v for v in for_cfg["nodes"]["items"]}
        assert sum(v["kind"]=="for_condition" for v in for_nodes.values())==1,for_cfg
        assert sum(v["kind"]=="loop_header" for v in for_nodes.values())==1,for_cfg
        iterator_inputs=[v for v in for_nodes.values() if v["kind"]=="iterator_input"]
        iterator_headers=[v for v in for_nodes.values() if v["kind"]=="iterator_next"]
        iterator_bindings=[v for v in for_nodes.values() if v["kind"]=="iterator_binding"]
        assert len(iterator_inputs)==len(iterator_headers)==3 and len(iterator_bindings)==4,for_cfg
        for_condition=next(v for v in for_nodes.values() if v["kind"]=="for_condition")
        assert {e["kind"] for e in for_condition["successors"]}=={"true","false"},for_cfg
        for inp in iterator_inputs:
            assert len(inp["successors"])==1 and inp["successors"][0]["kind"]=="next",inp
            header=for_nodes[inp["successors"][0]["target"]]
            assert header["kind"]=="iterator_next" and {e["kind"] for e in header["successors"]}=={"next_item","exhausted"},header
            next_item=next(e["target"] for e in header["successors"] if e["kind"]=="next_item")
            assert for_nodes[next_item]["kind"]=="iterator_binding",inp
            # A completed nonempty iteration returns to the exhaustion
            # decision without evaluating the input expression again.
            pending=[next_item]; iteration_nodes=set(); reached_header=False
            while pending:
                current=pending.pop()
                if current==header["id"]:
                    reached_header=True
                    continue
                if current in iteration_nodes:continue
                iteration_nodes.add(current)
                assert current!=inp["id"],(inp,header,for_cfg)
                pending.extend(e["target"] for e in for_nodes[current]["successors"])
            assert reached_header,(inp,header,for_cfg)
        assert any(any(for_nodes[e["target"]]["kind"]=="iterator_binding" for e in binding["successors"]) for binding in iterator_bindings),for_cfg
        for_break=next(v for v in for_nodes.values() if v["kind"]=="break")
        assert for_break["successors"]==[{"target":next(v["id"] for v in for_nodes.values() if v["kind"]=="return"),"kind":"break"}],for_cfg
        try_cfg=call("dm_get_control_flow",path="/",name="cfg_try_catch",limit=100)
        assert try_cfg["hasBody"] and try_cfg["allStatementKindsModeled"] and not try_cfg["unsupportedConstructs"],try_cfg
        try_nodes={v["id"]:v for v in try_cfg["nodes"]["items"]}
        try_entries=[v for v in try_nodes.values() if v["kind"]=="try_entry"]
        catch_entries=[v for v in try_nodes.values() if v["kind"]=="catch_entry"]
        catch_bindings=[v for v in try_nodes.values() if v["kind"]=="catch_binding"]
        assert len(try_entries)==2 and len(catch_entries)==2 and len(catch_bindings)==2,try_cfg
        assert {v["declaredName"] for v in catch_bindings}=={"inner","e"},try_cfg
        assert not any(e["target"]==try_cfg["unknown"] for n in try_nodes.values() for e in n["successors"]),try_cfg
        throw_nodes=[v for v in try_nodes.values() if v["kind"]=="throw"]
        assert len(throw_nodes)==3,try_cfg
        catch_target_by_name={}
        for entry in catch_entries:
            successor=next(e["target"] for e in entry["successors"] if e["kind"]=="catch")
            assert try_nodes[successor]["kind"]=="catch_binding",try_cfg
            catch_target_by_name[try_nodes[successor]["declaredName"]]=entry["id"]
        assert all(len([e for e in n["successors"] if e["kind"]=="throw"])==1 for n in throw_nodes),try_cfg
        assert {e["target"] for n in throw_nodes for e in n["successors"]}==set(catch_target_by_name.values()),try_cfg
        for binding_name,expected_incoming in (("inner",1),("e",2)):
            incoming=[n for n in throw_nodes if any(e["target"]==catch_target_by_name[binding_name] for e in n["successors"])]
            assert len(incoming)==expected_incoming,try_cfg
        crash_cfg=call("dm_get_control_flow",path="/",name="cfg_try_crash",limit=100)
        assert crash_cfg["allStatementKindsModeled"] and not crash_cfg["unsupportedConstructs"],crash_cfg
        crash_nodes={v["id"]:v for v in crash_cfg["nodes"]["items"]}
        crash=next(v for v in crash_nodes.values() if v["kind"]=="crash")
        assert crash["successors"]==[{"target":crash_cfg["exit"],"kind":"crash"}],crash_cfg
        caught_throw=next(v for v in crash_nodes.values() if v["kind"]=="throw")
        assert crash_nodes[caught_throw["successors"][0]["target"]]["kind"]=="catch_entry",crash_cfg
        multi_cfg=call("dm_get_control_flow",path="/",name="cfg_try_multi",limit=100)
        assert not multi_cfg["allStatementKindsModeled"] and "multiple_catch_parameters" in multi_cfg["unsupportedConstructs"],multi_cfg
        no_throw_cfg=call("dm_get_control_flow",path="/",name="cfg_try_no_throw",limit=100)
        assert no_throw_cfg["allStatementKindsModeled"] and not no_throw_cfg["unsupportedConstructs"],no_throw_cfg
        no_throw_nodes={v["id"]:v for v in no_throw_cfg["nodes"]["items"]}
        no_throw_catch=next(v for v in no_throw_nodes.values() if v["kind"]=="catch_entry")
        no_throw_binding=next(v for v in no_throw_nodes.values() if v["kind"]=="catch_binding")
        assert not no_throw_catch["reachableInGraph"] and not no_throw_binding["reachableInGraph"],no_throw_cfg
        rethrow_cfg=call("dm_get_control_flow",path="/",name="cfg_try_rethrow",limit=100)
        assert rethrow_cfg["allStatementKindsModeled"] and not rethrow_cfg["unsupportedConstructs"],rethrow_cfg
        rethrow_nodes={v["id"]:v for v in rethrow_cfg["nodes"]["items"]}
        rethrow_catches={}
        for entry in (v for v in rethrow_nodes.values() if v["kind"]=="catch_entry"):
            bound=next(e["target"] for e in entry["successors"] if e["kind"]=="catch")
            rethrow_catches[rethrow_nodes[bound]["declaredName"]]=entry["id"]
        rethrow_throws=[v for v in rethrow_nodes.values() if v["kind"]=="throw"]
        assert len(rethrow_throws)==3 and all(len(v["successors"])==1 for v in rethrow_throws),rethrow_cfg
        assert {v["successors"][0]["target"] for v in rethrow_throws}=={rethrow_catches["inner"],rethrow_catches["outer"],rethrow_cfg["exit"]},rethrow_cfg
        outer_throw=next(v for v in rethrow_throws if v["successors"][0]["target"]==rethrow_cfg["exit"])
        assert outer_throw["successors"][0]["kind"]=="throw",rethrow_cfg
        # Labels retain their nested CFG. A labeled break exits the whole
        # selected block; continue skips inner loops/switches and targets
        # the selected directly contained loop's actual next-iteration node.
        label_graphs={}
        for proc_name in ("cfg_label_block","cfg_label_nested","cfg_label_classic","cfg_label_do",
                          "cfg_label_iterator","cfg_label_infinite","cfg_label_range","cfg_label_key_value","cfg_label_try"):
            graph=call("dm_get_control_flow",path="/",name=proc_name,limit=100)
            assert graph["allStatementKindsModeled"] and not graph["unsupportedConstructs"] and not graph["complete"],graph
            nodes={n["id"]:n for n in graph["nodes"]["items"]}
            assert len(nodes)==graph["nodes"]["total"] and any(n["kind"]=="label" for n in nodes.values()),graph
            label_name="finish" if proc_name=="cfg_label_block" else "outer"
            assert all(n["labelName"]==label_name for n in nodes.values()
                       if n["kind"] in ("label","labeled_break","labeled_continue")),graph
            assert not any(e["target"]==graph["unknown"] for n in nodes.values() for e in n["successors"]),graph
            final=next(n for n in nodes.values() if n["kind"]=="return")
            assert all(n["successors"]==[{"target":final["id"],"kind":"break"}]
                       for n in nodes.values() if n["kind"]=="labeled_break"),graph
            label_graphs[proc_name]=graph
            if proc_name=="cfg_label_block":
                assert sum(n["kind"]=="expression" for n in nodes.values())==2,graph
                continue
            if proc_name in ("cfg_label_nested","cfg_label_try"):
                target=min((n for n in nodes.values() if n["kind"]=="loop_condition"),key=lambda n:n["location"]["line"])["id"]
                assert any(n["kind"]=="switch_input" for n in nodes.values()),graph
            elif proc_name=="cfg_label_classic":
                condition=next(n for n in nodes.values() if n["kind"]=="for_condition")
                target=next(n["id"] for n in nodes.values() if n["kind"]=="expression"
                            and n["successors"]==[{"target":condition["id"],"kind":"next"}])
            elif proc_name=="cfg_label_do":
                target=max((n for n in nodes.values() if n["kind"]=="loop_condition"),key=lambda n:n["location"]["line"])["id"]
            elif proc_name=="cfg_label_infinite":
                target=next(n["id"] for n in nodes.values() if n["kind"]=="loop_header")
            else:
                inputs=next(n for n in nodes.values() if n["kind"]=="iterator_input")
                assert len(inputs["successors"])==1 and inputs["successors"][0]["kind"]=="next",graph
                target=inputs["successors"][0]["target"]
                assert nodes[target]["kind"]=="iterator_next" and {e["kind"] for e in nodes[target]["successors"]}=={"next_item","exhausted"},graph
                binding=next(e["target"] for e in nodes[target]["successors"] if e["kind"]=="next_item")
                assert nodes[binding]["kind"]=="iterator_binding",graph
            transfers=[n for n in nodes.values() if n["kind"]=="labeled_continue"]
            assert len(transfers)==1 and transfers[0]["successors"]==[{"target":target,"kind":"continue"}],graph
        label_page=call("dm_get_control_flow",path="/",name="cfg_label_nested",offset=1,limit=1,expectedRevision=label_graphs["cfg_label_nested"]["revision"])
        assert label_page["nodes"]["items"]==label_graphs["cfg_label_nested"]["nodes"]["items"][1:2],label_page
        duplicate_graph=call("dm_get_control_flow",path="/",name="cfg_label_duplicate",limit=100)
        assert duplicate_graph["allStatementKindsModeled"] and not duplicate_graph["unsupportedConstructs"],duplicate_graph
        duplicate_nodes=duplicate_graph["nodes"]["items"]
        duplicate_labels=[n for n in duplicate_nodes if n["kind"]=="label"]
        duplicate_break=next(n for n in duplicate_nodes if n["kind"]=="labeled_break")
        duplicate_next=next(n for n in duplicate_nodes if n["kind"]=="expression")
        assert len(duplicate_labels)==2 and all(n["labelName"]=="duplicate" for n in duplicate_labels+[duplicate_break]),duplicate_graph
        assert duplicate_break["successors"]==[{"target":duplicate_next["id"],"kind":"break"}],duplicate_graph
        assert duplicate_next["location"]["line"]>duplicate_break["location"]["line"],duplicate_graph
        label_graphs["cfg_label_duplicate"]=duplicate_graph
        for proc_name,reason in (("cfg_label_missing","unresolved_label"),("cfg_label_expired","unresolved_label"),
                                 ("cfg_label_continue_block","labeled_continue_target"),
                                 ("cfg_label_continue_multiple","labeled_continue_target"),
                                 ("cfg_label_spawn","spawn")):
            graph=call("dm_get_control_flow",path="/",name=proc_name,limit=100)
            assert not graph["allStatementKindsModeled"] and reason in graph["unsupportedConstructs"],graph
            assert any(e["target"]==graph["unknown"] and e["kind"]=="unmodeled"
                       for n in graph["nodes"]["items"] for e in n["successors"]),graph
            for tool in ("dm_get_reaching_definitions","dm_get_ssa"):
                unsupported=call(tool,path="/",name=proc_name,variable="flag")
                assert unsupported["status"]=="unsupported" and reason in unsupported["unsupportedConstructs"],unsupported
            label_graphs[proc_name]=graph
        for proc_name,expected_direction in (("cfg_goto_forward","forward"),("cfg_goto_backward","backward"),("cfg_goto_block","forward")):
            graph=call("dm_get_control_flow",path="/",name=proc_name,limit=100)
            assert graph["allStatementKindsModeled"] and not graph["unsupportedConstructs"] and not graph["complete"],graph
            nodes={n["id"]:n for n in graph["nodes"]["items"]}
            jump=next(n for n in nodes.values() if n["kind"]=="goto")
            evidence=jump["gotoEvidence"]
            assert evidence["status"]=="resolved_same_block" and not evidence["complete"],graph
            assert evidence["direction"]==expected_direction and not evidence["candidatesTruncated"],graph
            assert evidence["candidateCount"]==1 and not evidence["opaqueSpawnPresent"],graph
            assert evidence["reason"]=="unique_same_block_without_crossed_declaration_or_opaque_spawn",graph
            candidate=evidence["candidates"][0]
            assert evidence["resolvedNodeId"]==candidate["nodeId"],graph
            target=nodes[candidate["nodeId"]]
            assert target["kind"]=="label" and target["labelName"]==jump["labelName"],graph
            assert candidate["relation"]=="same_block" and candidate["sameExceptionRegion"],graph
            assert candidate["directDeclarationsBetween"]==0 and candidate["blockId"]==evidence["sourceBlockId"],graph
            assert jump["successors"]==[{"target":target["id"],"kind":"goto"}],graph
            assert not any(e["target"]==graph["unknown"] for n in nodes.values() for e in n["successors"]),graph
            if proc_name=="cfg_goto_forward":
                skipped=[n for n in nodes.values() if n["kind"]=="expression" and n["location"]["line"]<target["location"]["line"]]
                assert len(skipped)==1 and not skipped[0]["reachableInGraph"],graph
            elif proc_name=="cfg_goto_backward":
                assert target["successors"] and target["successors"][0]["kind"]=="next",graph
            else:
                current=target["id"]; chain=[]
                while nodes[current]["kind"]!="return":
                    successors=nodes[current]["successors"]
                    assert len(successors)==1 and successors[0]["kind"]=="next",graph
                    current=successors[0]["target"]
                    chain.append(nodes[current]["kind"])
                assert chain.count("expression")==2,graph
            position=graph["nodes"]["items"].index(jump)
            page=call("dm_get_control_flow",path="/",name=proc_name,offset=position,limit=1,expectedRevision=graph["revision"])
            assert page["nodes"]["items"]==[jump],page
            label_graphs[proc_name]=graph
        for proc_name in ("cfg_goto_inventory","cfg_goto_regions","cfg_goto_descendant","cfg_goto_opaque","cfg_goto_other",
                          "cfg_goto_declaration","cfg_goto_duplicate","cfg_goto_spawn_sameblock"):
            graph=call("dm_get_control_flow",path="/",name=proc_name,limit=100)
            nodes={n["id"]:n for n in graph["nodes"]["items"]}
            gotos=[n for n in nodes.values() if n["kind"]=="goto"]
            assert gotos and not graph["allStatementKindsModeled"],graph
            for jump in gotos:
                evidence=jump["gotoEvidence"]
                assert evidence["status"]=="review_only" and not evidence["complete"],graph
                assert not evidence["candidatesTruncated"],graph
                assert jump["successors"]==[{"target":graph["unknown"],"kind":"unmodeled"}],graph
                for candidate in evidence["candidates"]:
                    target=nodes[candidate["nodeId"]]
                    assert target["kind"]=="label" and target["labelName"]==jump["labelName"],graph
                    assert target["labelSite"]=={"blockId":candidate["blockId"],"statementOrdinal":candidate["statementOrdinal"]},graph
                if proc_name in ("cfg_goto_inventory","cfg_goto_duplicate"):
                    assert evidence["candidateCount"]==2,graph
                    assert evidence["reason"]=="ambiguous_same_name_label",graph
                    same=next(c for c in evidence["candidates"] if c["relation"]=="same_block")
                    expected_crossed=1 if proc_name=="cfg_goto_inventory" else 0
                    assert same["directDeclarationsBetween"]==expected_crossed and same["sameExceptionRegion"],graph
                    assert {c["relation"] for c in evidence["candidates"]}=={"same_block","descendant_block"},graph
                elif proc_name=="cfg_goto_declaration":
                    assert evidence["candidateCount"]==1 and not evidence["opaqueSpawnPresent"],graph
                    assert evidence["reason"]=="direct_declaration_between",graph
                    candidate=evidence["candidates"][0]
                    assert candidate["relation"]=="same_block" and candidate["sameExceptionRegion"],graph
                    assert candidate["directDeclarationsBetween"]==1,graph
                elif proc_name=="cfg_goto_spawn_sameblock":
                    assert evidence["candidateCount"]==1 and evidence["opaqueSpawnPresent"],graph
                    assert evidence["reason"]=="opaque_spawn_present",graph
                    candidate=evidence["candidates"][0]
                    assert candidate["relation"]=="same_block" and candidate["sameExceptionRegion"],graph
                    assert candidate["directDeclarationsBetween"]==0,graph
                elif proc_name=="cfg_goto_regions":
                    assert evidence["candidateCount"]==1,graph
                    assert evidence["reason"]=="not_same_lexical_block",graph
                    candidate=evidence["candidates"][0]
                    assert candidate["relation"]=="ancestor_block" and not candidate["sameExceptionRegion"] and candidate["directDeclarationsBetween"] is None,graph
                elif proc_name=="cfg_goto_descendant":
                    assert evidence["candidateCount"]==1 and evidence["candidates"][0]["relation"]=="descendant_block",graph
                    assert evidence["reason"]=="not_same_lexical_block",graph
                elif proc_name=="cfg_goto_other":
                    assert evidence["candidateCount"]==1 and evidence["candidates"][0]["relation"]=="other_block",graph
                    assert evidence["reason"]=="not_same_lexical_block",graph
                else:
                    assert evidence["candidateCount"]==0 and evidence["opaqueSpawnPresent"],graph
                    assert evidence["reason"]=="opaque_spawn_present",graph
            label_graphs[proc_name]=graph
        for proc_name,count in (("cfg_goto_cap",10),("cfg_goto_missing",0)):
            graph=call("dm_get_control_flow",path="/",name=proc_name,limit=100)
            jump=next(n for n in graph["nodes"]["items"] if n["kind"]=="goto")
            evidence=jump["gotoEvidence"]
            assert evidence["candidateCount"]==count and len(evidence["candidates"])==min(count,8),graph
            assert evidence["candidatesTruncated"]==(count>8) and not evidence["complete"],graph
            assert not evidence["opaqueSpawnPresent"] and evidence["status"]=="review_only",graph
            assert evidence["reason"]==("ambiguous_same_name_label" if count>1 else "missing_same_name_label"),graph
            assert jump["successors"]==[{"target":graph["unknown"],"kind":"unmodeled"}],graph
            position=graph["nodes"]["items"].index(jump)
            page=call("dm_get_control_flow",path="/",name=proc_name,offset=position,limit=1,expectedRevision=graph["revision"])
            assert page["nodes"]["items"]==[jump],page
            label_graphs[proc_name]=graph
        rd=call("dm_get_reaching_definitions",path="/",name="rd_probe",variable="value",limit=100)
        assert rd["status"]=="analyzed" and rd["bindingKind"]=="local" and len(rd["definitions"])==4,rd
        assert rd["solver"]=="monotone-worklist-v1" and rd["semanticIrVersion"]==1 and rd["iterations"]>=1,rd
        assert rd["procedure"]["symbolId"],rd
        rd_nodes={v["id"]:v for v in rd["nodes"]["items"]}
        ret=next(v for v in rd_nodes.values() if v["kind"]=="return")
        assert ret["reads"] and len(ret["reachingDefinitions"])==3,rd
        assert ret["useDef"]==ret["reachingDefinitions"],ret
        assert all(ret["id"] in rd_nodes[d]["defUse"]["items"] for d in ret["useDef"]),rd
        initial=next(v for v in rd_nodes.values() if v["kind"]=="declaration")
        assert initial["id"] not in ret["reachingDefinitions"],rd
        increment=next(v for v in rd_nodes.values() if v["reads"] and v["defines"])
        assert increment["id"] in increment["reachingDefinitions"],rd
        rd_cfg=call("dm_get_control_flow",path="/",name="rd_probe",limit=100)
        assert {v["id"] for v in rd_cfg["nodes"]["items"]}==set(rd_nodes),rd_cfg
        rd_page=call("dm_get_reaching_definitions",path="/",name="rd_probe",variable="value",offset=1,limit=1,expectedRevision=rd["revision"])
        assert rd_page["nodes"]["items"]==rd["nodes"]["items"][1:2],rd_page
        parameter=call("dm_get_reaching_definitions",path="/",name="rd_probe",variable="amount",limit=100)
        assert parameter["status"]=="analyzed" and parameter["bindingKind"]=="parameter" and 0 in parameter["definitions"],parameter
        shadow=call("dm_get_reaching_definitions",path="/",name="rd_shadow",variable="value")
        assert shadow["status"]=="unsupported" and "ambiguous_or_unsupported_binding" in shadow["analysisIssues"],shadow
        assert len(shadow["bindingCandidates"])==2,shadow
        shadow_cfg=call("dm_get_control_flow",path="/",name="rd_shadow",limit=100)
        shadow_declarations=sorted((n for n in shadow_cfg["nodes"]["items"] if n["declaredName"]=="value"),key=lambda n:n["location"]["line"])
        outer,inner=shadow_declarations
        for selected,excluded in ((outer,inner),(inner,outer)):
            scoped=call("dm_get_reaching_definitions",path="/",name="rd_shadow",variable="value",bindingNodeId=selected["id"],limit=100)
            assert scoped["status"]=="analyzed" and scoped["bindingNodeId"]==selected["id"],scoped
            assert scoped["definitions"]==[selected["id"]],scoped
            reads=[n for n in scoped["nodes"]["items"] if n["reads"]]
            assert len(reads)==1 and reads[0]["useDef"]==[selected["id"]],scoped
            assert all(not n["defines"] for n in scoped["nodes"]["items"] if n["id"]==excluded["id"]),scoped
        # A local declaration after an earlier unrelated statement is valid.
        late=call("dm_get_reaching_definitions",path="/",name="rd_late",variable="value")
        assert late["status"]=="analyzed" and len(late["definitions"])==1,late
        assert next(n for n in late["nodes"]["items"] if n["kind"]=="return")["useDef"]==late["definitions"],late
        opaque_rd=call("dm_get_reaching_definitions",path="/",name="cfg_opaque",variable="value")
        assert opaque_rd["status"]=="unsupported",opaque_rd
        rd_switch=call("dm_get_reaching_definitions",path="/",name="rd_switch",variable="result",limit=100)
        assert rd_switch["status"]=="analyzed" and len(rd_switch["definitions"])==4,rd_switch
        switch_rd_nodes={v["id"]:v for v in rd_switch["nodes"]["items"]}
        switch_decl=next(v for v in switch_rd_nodes.values() if v["kind"]=="declaration")
        switch_assignments=[v for v in switch_rd_nodes.values() if v["kind"]=="expression" and v["defines"]]
        switch_ret=next(v for v in switch_rd_nodes.values() if v["kind"]=="return")
        assert len(switch_assignments)==3,rd_switch
        assert all(v["reachingDefinitions"]==[switch_decl["id"]] for v in switch_assignments),rd_switch
        assert set(switch_ret["reachingDefinitions"])=={v["id"] for v in switch_assignments},rd_switch
        assert switch_decl["id"] not in switch_ret["reachingDefinitions"],rd_switch
        rd_for_total=call("dm_get_reaching_definitions",path="/",name="rd_for_var",variable="total",limit=100)
        assert rd_for_total["status"]=="analyzed" and len(rd_for_total["definitions"])==2,rd_for_total
        for_total_nodes={v["id"]:v for v in rd_for_total["nodes"]["items"]}
        for_total_ret=next(v for v in for_total_nodes.values() if v["kind"]=="return")
        assert set(for_total_ret["reachingDefinitions"])==set(rd_for_total["definitions"]),rd_for_total
        for_total_update=next(v for v in for_total_nodes.values() if v["id"] in rd_for_total["definitions"] and v["kind"]=="expression")
        assert for_total_update["reads"] and for_total_update["defines"],rd_for_total
        assert for_total_update["id"] in for_total_update["reachingDefinitions"],rd_for_total
        rd_for_item=call("dm_get_reaching_definitions",path="/",name="rd_for_item",variable="item",limit=100)
        assert rd_for_item["status"]=="analyzed" and len(rd_for_item["definitions"])==1,rd_for_item
        for_item_nodes={v["id"]:v for v in rd_for_item["nodes"]["items"]}
        for_item_binding=for_item_nodes[rd_for_item["definitions"][0]]
        assert for_item_binding["kind"]=="iterator_binding" and for_item_binding["defines"],rd_for_item
        for_item_reads=[v for v in for_item_nodes.values() if v["reads"]]
        assert len(for_item_reads)==1 and for_item_reads[0]["useDef"]==[for_item_binding["id"]],rd_for_item
        assert not any(v["reads"] for v in for_item_nodes.values() if v["kind"]=="return"),rd_for_item
        rd_for_result=call("dm_get_reaching_definitions",path="/",name="rd_for_item",variable="result",limit=100)
        assert rd_for_result["status"]=="analyzed" and len(rd_for_result["definitions"])==2,rd_for_result
        for_result_ret=next(n for n in rd_for_result["nodes"]["items"] if n["kind"]=="return")
        # The zero-item path retains the initial value; exhaustion after
        # one or more items also carries the body's last assignment.
        assert set(for_result_ret["useDef"])==set(rd_for_result["definitions"]),rd_for_result
        rd_try=call("dm_get_reaching_definitions",path="/",name="rd_try",variable="result",limit=100)
        assert rd_try["status"]=="analyzed" and rd_try["bindingKind"]=="local" and len(rd_try["definitions"])==3,rd_try
        rd_try_nodes={v["id"]:v for v in rd_try["nodes"]["items"]}
        rd_try_ret=next(v for v in rd_try_nodes.values() if v["kind"]=="return")
        rd_try_decl=next(v for v in rd_try_nodes.values() if v["kind"]=="declaration")
        assert rd_try_ret["reads"] and len(rd_try_ret["reachingDefinitions"])==2,rd_try
        assert rd_try_decl["id"] not in rd_try_ret["reachingDefinitions"],rd_try
        assert set(rd_try_ret["reachingDefinitions"])==set(rd_try["definitions"])-{rd_try_decl["id"]},rd_try
        assert any(v["kind"]=="catch_binding" for v in rd_try_nodes.values()),rd_try
        rd_try_cfg=call("dm_get_control_flow",path="/",name="rd_try",limit=100,expectedRevision=rd_try["revision"])
        try_shadow_cfg=call("dm_get_control_flow",path="/",name="rd_try_shadow",limit=100)
        try_shadow_declarations=[v for v in try_shadow_cfg["nodes"]["items"] if v["declaredName"]=="e"]
        assert {v["kind"] for v in try_shadow_declarations}=={"declaration","catch_binding"},try_shadow_cfg
        outer_e=next(v for v in try_shadow_declarations if v["kind"]=="declaration")
        catch_e=next(v for v in try_shadow_declarations if v["kind"]=="catch_binding")
        rd_try_outer=call("dm_get_reaching_definitions",path="/",name="rd_try_shadow",variable="e",bindingNodeId=outer_e["id"],limit=100)
        assert rd_try_outer["status"]=="analyzed" and rd_try_outer["bindingNodeId"]==outer_e["id"],rd_try_outer
        outer_e_nodes={v["id"]:v for v in rd_try_outer["nodes"]["items"]}
        outer_e_assignment=next(v["id"] for v in outer_e_nodes.values() if v["kind"]=="expression" and v["defines"])
        assert set(rd_try_outer["definitions"])=={outer_e["id"],outer_e_assignment},rd_try_outer
        outer_e_reads=[v for v in outer_e_nodes.values() if v["reads"]]
        assert len(outer_e_reads)==1 and outer_e_reads[0]["kind"]=="return",rd_try_outer
        assert outer_e_reads[0]["useDef"]==[outer_e_assignment],rd_try_outer
        rd_try_catch=call("dm_get_reaching_definitions",path="/",name="rd_try_shadow",variable="e",bindingNodeId=catch_e["id"],limit=100)
        assert rd_try_catch["status"]=="analyzed" and rd_try_catch["bindingNodeId"]==catch_e["id"],rd_try_catch
        assert rd_try_catch["definitions"]==[catch_e["id"]],rd_try_catch
        catch_e_nodes={v["id"]:v for v in rd_try_catch["nodes"]["items"]}
        catch_e_reads=[v for v in catch_e_nodes.values() if v["reads"]]
        assert len(catch_e_reads)==1 and catch_e_reads[0]["kind"]=="return" and catch_e_reads[0]["useDef"]==[catch_e["id"]],rd_try_catch
        rd_label_block=call("dm_get_reaching_definitions",path="/",name="cfg_label_block",variable="value",limit=100)
        assert rd_label_block["status"]=="analyzed" and len(rd_label_block["definitions"])==3,rd_label_block
        label_block_nodes={n["id"]:n for n in rd_label_block["nodes"]["items"]}
        label_block_ret=next(n for n in label_block_nodes.values() if n["kind"]=="return")
        assert set(label_block_ret["useDef"])=={n["id"] for n in label_block_nodes.values() if n["kind"]=="expression"},rd_label_block
        rd_label_loop=call("dm_get_reaching_definitions",path="/",name="rd_label_loop",variable="value",limit=100)
        assert rd_label_loop["status"]=="analyzed" and len(rd_label_loop["definitions"])==4,rd_label_loop
        label_loop_nodes={n["id"]:n for n in rd_label_loop["nodes"]["items"]}
        label_loop_ret=next(n for n in label_loop_nodes.values() if n["kind"]=="return")
        label_loop_unreachable=[n for n in label_loop_nodes.values() if n["defines"] and not n["reachableInGraph"]]
        assert len(label_loop_unreachable)==1,rd_label_loop
        assert set(label_loop_ret["useDef"])==set(rd_label_loop["definitions"])-{label_loop_unreachable[0]["id"]},rd_label_loop
        rd_label_try=call("dm_get_reaching_definitions",path="/",name="cfg_label_try",variable="value",limit=100)
        assert rd_label_try["status"]=="analyzed" and len(rd_label_try["definitions"])==4,rd_label_try
        label_try_nodes=rd_label_try["nodes"]["items"]
        label_try_unreachable=[n for n in label_try_nodes if n["defines"] and not n["reachableInGraph"]]
        assert len(label_try_unreachable)==1,rd_label_try
        label_try_ret=next(n for n in label_try_nodes if n["kind"]=="return")
        assert set(label_try_ret["useDef"])==set(rd_label_try["definitions"])-{label_try_unreachable[0]["id"]},rd_label_try
        label_shadow_cfg=call("dm_get_control_flow",path="/",name="rd_label_shadow",limit=100)
        label_shadow_declarations=sorted((n for n in label_shadow_cfg["nodes"]["items"] if n["declaredName"]=="value"),key=lambda n:n["location"]["line"])
        assert len(label_shadow_declarations)==2,label_shadow_cfg
        label_outer,label_inner=label_shadow_declarations
        rd_label_outer=call("dm_get_reaching_definitions",path="/",name="rd_label_shadow",variable="value",bindingNodeId=label_outer["id"],limit=100)
        rd_label_inner=call("dm_get_reaching_definitions",path="/",name="rd_label_shadow",variable="value",bindingNodeId=label_inner["id"],limit=100)
        assert rd_label_outer["status"]==rd_label_inner["status"]=="analyzed",(rd_label_outer,rd_label_inner)
        assert rd_label_outer["definitions"]==[label_outer["id"]],rd_label_outer
        assert len(rd_label_inner["definitions"])==2 and label_inner["id"] in rd_label_inner["definitions"],rd_label_inner
        assert [n["kind"] for n in rd_label_outer["nodes"]["items"] if n["reads"]]==["return"],rd_label_outer
        assert [n["kind"] for n in rd_label_inner["nodes"]["items"] if n["reads"]]==["expression"],rd_label_inner
        rd_goto_forward=call("dm_get_reaching_definitions",path="/",name="rd_goto_forward",variable="value",limit=100)
        assert rd_goto_forward["status"]=="analyzed" and len(rd_goto_forward["definitions"])==3,rd_goto_forward
        goto_forward_nodes={n["id"]:n for n in rd_goto_forward["nodes"]["items"]}
        goto_forward_decl=next(n for n in goto_forward_nodes.values() if n["kind"]=="declaration")
        goto_forward_assignments=[n for n in goto_forward_nodes.values() if n["kind"]=="expression" and n["defines"]]
        assert len(goto_forward_assignments)==2,rd_goto_forward
        goto_forward_skipped=next(n for n in goto_forward_assignments if not n["reachableInGraph"])
        goto_forward_update=next(n for n in goto_forward_assignments if n["reachableInGraph"])
        goto_forward_return=next(n for n in goto_forward_nodes.values() if n["kind"]=="return")
        assert goto_forward_update["reads"] and goto_forward_update["useDef"]==[goto_forward_decl["id"]],rd_goto_forward
        assert goto_forward_return["useDef"]==[goto_forward_update["id"]],rd_goto_forward
        assert goto_forward_skipped["defines"] and not goto_forward_skipped["useDef"],rd_goto_forward
        rd_goto_backward=call("dm_get_reaching_definitions",path="/",name="rd_goto_backward",variable="value",limit=100)
        assert rd_goto_backward["status"]=="analyzed" and len(rd_goto_backward["definitions"])==2,rd_goto_backward
        goto_backward_nodes={n["id"]:n for n in rd_goto_backward["nodes"]["items"]}
        goto_backward_decl=next(n for n in goto_backward_nodes.values() if n["kind"]=="declaration")
        goto_backward_update=next(n for n in goto_backward_nodes.values() if n["kind"]=="expression" and n["defines"])
        goto_backward_condition=next(n for n in goto_backward_nodes.values() if n["kind"]=="if_condition")
        goto_backward_returns=[n for n in goto_backward_nodes.values() if n["kind"]=="return"]
        goto_backward_reachable_returns=[n for n in goto_backward_returns if n["reachableInGraph"]]
        goto_backward_unreachable_returns=[n for n in goto_backward_returns if not n["reachableInGraph"]]
        assert goto_backward_update["reads"] and goto_backward_update["defines"],rd_goto_backward
        assert set(goto_backward_update["useDef"])=={goto_backward_decl["id"],goto_backward_update["id"]},rd_goto_backward
        assert goto_backward_condition["useDef"]==[goto_backward_update["id"]],rd_goto_backward
        assert len(goto_backward_reachable_returns)==1 and len(goto_backward_unreachable_returns)==1,rd_goto_backward
        assert goto_backward_reachable_returns[0]["useDef"]==[goto_backward_update["id"]],rd_goto_backward
        assert not goto_backward_unreachable_returns[0]["useDef"],rd_goto_backward
        rd_goto_block=call("dm_get_reaching_definitions",path="/",name="cfg_goto_block",variable="value",limit=100)
        assert rd_goto_block["status"]=="analyzed" and len(rd_goto_block["definitions"])==4,rd_goto_block
        goto_block_nodes={n["id"]:n for n in rd_goto_block["nodes"]["items"]}
        goto_block_assignments=[n for n in goto_block_nodes.values() if n["kind"]=="expression" and n["defines"]]
        assert len(goto_block_assignments)==3,rd_goto_block
        goto_block_skipped=next(n for n in goto_block_assignments if not n["reachableInGraph"])
        goto_block_reached=[n for n in goto_block_assignments if n["reachableInGraph"]]
        assert len(goto_block_reached)==2 and not goto_block_skipped["useDef"],rd_goto_block
        goto_block_first=next(n for n in goto_block_reached if not n["reads"])
        goto_block_second=next(n for n in goto_block_reached if n["reads"])
        goto_block_return=next(n for n in goto_block_nodes.values() if n["kind"]=="return")
        assert not goto_block_first["useDef"] and goto_block_second["useDef"]==[goto_block_first["id"]],rd_goto_block
        assert goto_block_return["useDef"]==[goto_block_second["id"]],rd_goto_block
        label_graphs["rd_label_loop"]=call("dm_get_control_flow",path="/",name="rd_label_loop",limit=100)
        label_graphs["rd_label_shadow"]=label_shadow_cfg
        label_graphs["rd_goto_forward"]=call("dm_get_control_flow",path="/",name="rd_goto_forward",limit=100)
        label_graphs["rd_goto_backward"]=call("dm_get_control_flow",path="/",name="rd_goto_backward",limit=100)
        # Independent set-intersection oracle checks the immediate dominator
        # tree and frontier on both a branch/loop join and an unreachable tail.
        for proc_name,graph in (("cfg_probe",cfg),("rd_probe",rd_cfg),("cfg_opaque",opaque),("cfg_switch",switch_cfg),("cfg_for_loops",for_cfg),("cfg_try_catch",try_cfg),("cfg_try_crash",crash_cfg),("rd_try",rd_try_cfg),("rd_try_shadow",try_shadow_cfg),*label_graphs.items()):
            dom=call("dm_get_dominators",path="/",name=proc_name,limit=100,expectedRevision=graph["revision"])
            actual={n["id"]:n for n in dom["nodes"]["items"]}
            original={n["id"]:n for n in graph["nodes"]["items"]}
            assert set(actual)==set(original),dom
            assert dom["procedure"]["symbolId"]==graph["procedure"]["symbolId"],dom
            assert dom["semanticIrVersion"]==1,dom
            reachable={n for n,v in original.items() if v["reachableInGraph"]}
            entry=graph["entry"]
            pred={n:{p for p in reachable if any(e["target"]==n for e in original[p]["successors"])} for n in reachable}
            expected={n:({entry} if n==entry else set(reachable)) for n in reachable}
            while True:
                updated={n:({entry} if n==entry else {n}|set.intersection(*(expected[p] for p in pred[n]))) for n in reachable}
                if updated==expected:break
                expected=updated
            for n,row in actual.items():
                if n not in reachable:
                    assert not row["reachableInGraph"] and row["immediateDominator"] is None and not row["dominanceFrontier"],row
                    continue
                strict=expected[n]-{n}
                immediate=next((v for v in strict if strict-{v} <= expected[v]),None)
                frontier={v for v in reachable if any(n in expected[p] for p in pred[v]) and not (n!=v and n in expected[v])}
                assert row["immediateDominator"]==immediate and set(row["dominanceFrontier"])==frontier,(proc_name,row,expected)
                assert set(row["predecessors"])==pred[n],row
                assert set(row["dominatorChildren"])=={v for v,r in actual.items() if r["immediateDominator"]==n},row
            assert dom["reachableNodes"]==len(reachable),dom
            assert dom["unsupportedConstructs"]==graph["unsupportedConstructs"],dom
            dom_page=call("dm_get_dominators",path="/",name=proc_name,offset=1,limit=1,expectedRevision=dom["revision"])
            assert dom_page["nodes"]["items"]==dom["nodes"]["items"][1:2],dom_page
        # SSA versions are unique, all phi operands refer to actual
        # reachable predecessors, and expanding phi origins reproduces
        # the independently computed may-reaching use-def sets.
        for proc_name,variable,binding,reference in (("rd_probe","value",None,rd),("rd_probe","amount",None,parameter),("rd_late","value",None,late),("rd_shadow","value",inner["id"],scoped),("rd_switch","result",None,rd_switch),("rd_for_var","total",None,rd_for_total),("rd_for_item","item",None,rd_for_item),("rd_for_item","result",None,rd_for_result),("rd_try","result",None,rd_try),("rd_try_shadow","e",outer_e["id"],rd_try_outer),("rd_try_shadow","e",catch_e["id"],rd_try_catch),("cfg_label_block","value",None,rd_label_block),("rd_label_loop","value",None,rd_label_loop),("cfg_label_try","value",None,rd_label_try),("rd_label_shadow","value",label_outer["id"],rd_label_outer),("rd_label_shadow","value",label_inner["id"],rd_label_inner),("cfg_goto_block","value",None,rd_goto_block),("rd_goto_forward","value",None,rd_goto_forward),("rd_goto_backward","value",None,rd_goto_backward)):
            args=dict(path="/",name=proc_name,variable=variable,limit=100,expectedRevision=reference["revision"])
            if binding is not None:args["bindingNodeId"]=binding
            ssa=call("dm_get_ssa",**args)
            assert ssa["status"]=="analyzed" and ssa["undefinedVersion"]==0 and not ssa["complete"],ssa
            assert ssa["solver"]=="monotone-worklist-v1" and ssa["semanticIrVersion"]==1 and ssa["work"]>=1,ssa
            assert ssa["procedure"]["symbolId"]==reference["procedure"]["symbolId"],ssa
            ss_nodes={n["id"]:n for n in ssa["nodes"]["items"]}
            rr_nodes={n["id"]:n for n in reference["nodes"]["items"]}
            assert set(ss_nodes)==set(rr_nodes),ssa
            assert ssa["undefinedReads"]==sum(n["readVersion"]==0 for n in ss_nodes.values())==0,ssa
            assert ssa["undefinedPhiInputs"]==sum(o["version"]==0 for n in ss_nodes.values() if n["phi"] is not None for o in n["phi"]["operands"])==0,ssa
            version_writes={n["writeVersion"]:n["id"] for n in ss_nodes.values() if n["writeVersion"] is not None}
            version_phis={n["phi"]["version"]:n["phi"] for n in ss_nodes.values() if n["phi"] is not None}
            assert not set(version_writes)&set(version_phis),ssa
            assert len(version_writes)+len(version_phis)==ssa["versionCount"],ssa
            assert set(version_writes)|set(version_phis)==set(range(1,ssa["versionCount"]+1)),ssa
            graph=call("dm_get_control_flow",path="/",name=proc_name,limit=100,expectedRevision=ssa["revision"])
            for node in ss_nodes.values():
                if node["phi"] is not None:
                    preds={n["id"] for n in graph["nodes"]["items"] if n["reachableInGraph"] and any(e["target"]==node["id"] for e in n["successors"])}
                    assert {v["predecessor"] for v in node["phi"]["operands"]}==preds and node["liveIn"],node
                if node["readVersion"] is None:continue
                pending=[node["readVersion"]]; visited=set(); origins=set()
                while pending:
                    v=pending.pop()
                    if v in visited:continue
                    visited.add(v)
                    if v in version_writes:origins.add(version_writes[v])
                    elif v in version_phis:pending.extend(o["version"] for o in version_phis[v]["operands"])
                    else:assert v==0,ssa
                assert origins==set(rr_nodes[node["id"]]["useDef"]),(proc_name,variable,node,origins,rr_nodes[node["id"]])
            if proc_name=="rd_probe" and variable=="value":
                assert ssa["phiCount"]==1,ssa
                header=next(n for n in ss_nodes.values() if n["phi"] is not None)
                assert header["kind"]=="loop_condition" and len(header["phi"]["operands"])==3,header
            if proc_name=="rd_late":assert ssa["phiCount"]==0,ssa
            args.update(offset=1,limit=1)
            ssa_page=call("dm_get_ssa",**args)
            assert ssa_page["nodes"]["items"]==ssa["nodes"]["items"][1:2],ssa_page
            assert ssa_page["undefinedReads"]==ssa["undefinedReads"] and ssa_page["undefinedPhiInputs"]==ssa["undefinedPhiInputs"],ssa_page
        ambiguous_ssa=call("dm_get_ssa",path="/",name="rd_shadow",variable="value")
        assert ambiguous_ssa["status"]=="unsupported" and len(ambiguous_ssa["bindingCandidates"])==2,ambiguous_ssa
        boundaries=call("dm_get_interprocedural_flow",path="/",name="boundary_caller",limit=100)
        assert boundaries["hasBody"] and not boundaries["complete"] and boundaries["calls"]["total"]==2,boundaries
        first,second=boundaries["calls"]["items"]
        assert first["resolution"]=="exact" and first["target"]["name"]=="boundary_add",first
        b1,b2=first["boundary"],second["boundary"]
        assert b1["mappingStatus"]==b2["mappingStatus"]=="positional_candidate",boundaries
        assert [a["parameter"]["name"] for a in b1["arguments"]]==["a","b"],b1
        assert b1["returnDependency"]["status"]=="direct_parameter_expression",b1
        assert b1["returnDependency"]["parameterIndices"]==[0,1] and b1["returnDependency"]["providedArgumentInputs"]==["x","y"],b1
        assert b2["omittedParameters"]==["b"] and b2["returnDependency"]["status"]=="omitted_parameter_dependency",b2
        assert b2["returnDependency"]["omittedParameterIndices"]==[1],b2
        bpage=call("dm_get_interprocedural_flow",path="/",name="boundary_caller",offset=1,limit=1,expectedRevision=boundaries["revision"])
        assert bpage["calls"]["items"]==[second],bpage
        move=call("dm_prepare_type_move",path="/datum/type_move_source",destinationPath="/datum/type_move_destination_parent/moved",limit=100)
        assert not move["complete"] and not move["writesPerformed"] and not move["safeToApply"],move
        assert move["movedTypes"]==2 and move["externalInheritanceTypes"]==2,move
        assert move["destinationParentExists"] and move["blockingConflicts"]==0 and move["implicitParentChangeCandidates"]==1,move
        by_path={row["path"]:row for row in move["inventory"]["items"]}
        assert by_path["/datum/type_move_source"]["targetPath"]=="/datum/type_move_destination_parent/moved",move
        assert by_path["/datum/type_move_source/child"]["targetPath"]=="/datum/type_move_destination_parent/moved/child",move
        assert by_path["/datum/type_move_source"]["projectedPreservedParent"]=="/datum",move
        preservation=by_path["/datum/type_move_source"]["parentPreservation"]
        assert preservation["required"] and preservation["status"]=="implicit_parent_assignment_candidate",preservation
        assert preservation["proposedAssignment"]=="parent_type = /datum" and not preservation["automaticEdit"],preservation
        explicit_move=call("dm_prepare_type_move",path="/datum/type_move_explicit_same",destinationPath="/datum/type_move_destination_parent/explicit_same",expectedRevision=move["revision"])
        explicit_row=next(r for r in explicit_move["inventory"]["items"] if r["kind"]=="moved_type")
        explicit_parent=explicit_row["parentPreservation"]
        assert explicit_parent["required"] and explicit_parent["origin"]=="own_source_expression",explicit_parent
        assert explicit_parent["status"]=="existing_assignment_review" and explicit_parent["proposedAssignment"] is None,explicit_parent
        assert by_path["/datum/type_move_external"]["directParentMoves"],move
        assert not by_path["/datum/type_move_external/leaf"]["directParentMoves"],move
        move_page=call("dm_prepare_type_move",path="/datum/type_move_source",destinationPath="/datum/type_move_destination_parent/moved",offset=1,limit=1,expectedRevision=move["revision"])
        assert move_page["inventory"]["items"]==move["inventory"]["items"][1:2],move_page
        conflict_move=call("dm_prepare_type_move",path="/datum/type_move_source",destinationPath="/datum/type_move_conflict",limit=100)
        assert conflict_move["status"]=="conflicts_detected" and conflict_move["blockingConflicts"]==2,conflict_move
        invalid_move=call("dm_prepare_type_move",path="/datum/type_move_source",destinationPath="/datum/type_move_source/child/new")
        assert "error" in invalid_move,invalid_move
        dependencies=call("dm_get_type_move_dependencies",path="/datum/type_move_source",destinationPath="/datum/type_move_destination_parent/moved",limit=100,expectedRevision=move["revision"])
        assert not dependencies["complete"] and not dependencies["writesPerformed"] and not dependencies["scanLimited"],dependencies
        assert dependencies["kindCounts"]["field_type"]==3 and dependencies["kindCounts"]["parameter_type"]==2,dependencies
        assert dependencies["kindCounts"]["explicit_parent_type"]==1,dependencies
        assert dependencies["externalOwnerDependencies"]==5 and dependencies["unresolvedTargets"]==0,dependencies
        by_name={row["name"]:row for row in dependencies["dependencies"]["items"]}
        assert by_name["internal_link"]["projectedOwner"]=="/datum/type_move_destination_parent/moved",dependencies
        assert by_name["internal_link"]["projectedPath"]=="/datum/type_move_destination_parent/moved/child",dependencies
        assert by_name["global_move_link"]["owner"]=="/" and by_name["global_move_link"]["externalOwner"],dependencies
        assert by_name["consume_move"]["parameterIndex"]==0 and by_name["consume_move"]["projectedPath"].endswith("/moved/child"),dependencies
        dependency_page=call("dm_get_type_move_dependencies",path="/datum/type_move_source",destinationPath="/datum/type_move_destination_parent/moved",offset=1,limit=1,expectedRevision=dependencies["revision"])
        assert dependency_page["dependencies"]["items"]==dependencies["dependencies"]["items"][1:2],dependency_page
        # Resolve typed field declarations independently of the staging
        # layer, including bare declarations with no initializer.
        typed_lines=(root/"other.dm").read_text(encoding="utf-8").splitlines()
        for field_name in ("external_link","internal_link","global_move_link"):
            field_line=next(i for i,s in enumerate(typed_lines) if s.strip().endswith("/"+field_name))
            field_declaration=call("dm_get_definition",file="other.dm",line=field_line+1,column=typed_lines[field_line].index(field_name)+1)
            assert len(field_declaration["items"])==1,field_declaration
            symbol=field_declaration["items"][0]
            assert symbol["kind"]=="var" and symbol["resolution"]=="field_declaration",field_declaration
            assert symbol["owner"]==by_name[field_name]["owner"] and symbol["symbolId"]==by_name[field_name]["declarationSymbolId"],field_declaration
        ranged_dependencies=call("dm_get_type_move_dependencies",path="/datum/type_move_source",destinationPath="/datum/type_move_destination_parent/moved",limit=100,expectedRevision=move["revision"],includeSourceRanges=True)
        typed_ranges=ranged_dependencies["sourceRanges"]
        assert not typed_ranges["safeToApply"] and not typed_ranges["writesPerformed"],typed_ranges
        assert typed_ranges["verified"]+typed_ranges["reviewOnly"]==len(ranged_dependencies["dependencies"]["items"]),typed_ranges
        typed_by_name={ranged_dependencies["dependencies"]["items"][r["pageIndex"]]["name"]:r["range"] for r in typed_ranges["items"]}
        for name in ("external_link","internal_link","consume_move"):
            candidate=typed_by_name[name]
            assert candidate["status"]=="verified_source_candidate",typed_by_name
            row=by_name[name]
            assert candidate["declarationSymbolId"]==row["declarationSymbolId"] and not candidate["automaticEdit"],candidate
            expected=row["referencedPath"] if row["kind"]=="field_type" else row["referencedPath"][1:]
            projected=row["projectedPath"] if row["kind"]=="field_type" else row["projectedPath"][1:]
            assert candidate["expectedText"]==expected and candidate["newText"]==projected,candidate
            line=(root/candidate["file"]).read_text(encoding="utf-8").splitlines()[candidate["line"]-1]
            assert line[candidate["startColumn"]-1:candidate["endColumnExclusive"]-1]==expected,candidate
        parent_candidate=typed_by_name["parent_type"]
        assert parent_candidate["status"]=="verified_source_candidate",typed_by_name
        assert by_name["parent_type"]["owner"]=="/datum/type_move_external",by_name
        assert parent_candidate["expectedText"]=="/datum/type_move_source/child" and parent_candidate["newText"]=="/datum/type_move_destination_parent/moved/child",parent_candidate
        expressions=call("dm_get_type_move_expressions",path="/datum/type_move_source",destinationPath="/datum/type_move_destination_parent/moved",limit=100,expectedRevision=move["revision"])
        assert not expressions["complete"] and not expressions["writesPerformed"] and not expressions["scanLimited"],expressions
        expr_rows=[r for r in expressions["references"]["items"] if r["procedure"]["name"]=="type_move_expression_probe"]
        assert {r["kind"] for r in expr_rows}=={"local_type","constructor_type","type_expression"},expressions
        assert all(r["targetResolved"] and r["externalOwner"] for r in expr_rows),expressions
        assert next(r for r in expr_rows if r["kind"]=="type_expression")["projectedPath"]=="/datum/type_move_destination_parent/moved/child",expressions
        assert next(r for r in expr_rows if r["kind"]=="local_type")["name"]=="local_link",expressions
        expr_page=call("dm_get_type_move_expressions",path="/datum/type_move_source",destinationPath="/datum/type_move_destination_parent/moved",offset=1,limit=1,expectedRevision=expressions["revision"])
        assert expr_page["references"]["items"]==expressions["references"]["items"][1:2],expr_page
        # Resolve the original source-backed absolute type header at its
        # final segment, independently of TreeBlock scope-start coordinates.
        header_lines=(root/"other.dm").read_text(encoding="utf-8").splitlines()
        header_line=header_lines.index("/datum/type_move_source")+1
        header=call("dm_get_definition",file="other.dm",line=header_line,column=len("/datum/")+1)
        assert header["items"][0]["kind"]=="type" and header["items"][0]["owner"]=="/datum/type_move_source",header
        assert header["items"][0]["resolution"]=="type_declaration",header
        for eol_name in ("lf","crlf"):
            source_path="/datum/type_move_eol_"+eol_name
            eol_move=call("dm_prepare_type_move",path=source_path,destinationPath=source_path+"_new",limit=100,expectedRevision=move["revision"],includeSourceRanges=True)
            assert eol_move["sourceRanges"]["verified"]==1,eol_move
            candidate=eol_move["sourceRanges"]["items"][0]["range"]
            original_line=(root/candidate["file"]).read_bytes().splitlines(keepends=True)[candidate["line"]-1]
            assert original_line.endswith(b"\r\n" if eol_name=="crlf" else b"\n"),candidate
            if eol_name=="lf":
                assert not original_line.endswith(b"\r\n"),candidate
            assert original_line[candidate["startColumn"]-1:candidate["endColumnExclusive"]-1]==source_path.encode("ascii"),candidate
            assert not candidate["automaticEdit"] and not eol_move["sourceRanges"]["safeToApply"],eol_move
        ranged_move=call("dm_prepare_type_move",path="/datum/type_move_source",destinationPath="/datum/type_move_destination_parent/moved",limit=100,expectedRevision=move["revision"],includeSourceRanges=True)
        move_ranges=ranged_move["sourceRanges"]
        assert not move_ranges["safeToApply"] and not move_ranges["writesPerformed"],move_ranges
        assert move_ranges["verified"]>=1,move_ranges
        assert move_ranges["verified"]+move_ranges["reviewOnly"]==len(ranged_move["inventory"]["items"]),move_ranges
        for item in move_ranges["items"]:
            candidate=item["range"]
            if candidate["status"]=="verified_source_candidate":
                text=(root/candidate["file"]).read_text(encoding="utf-8").splitlines()[candidate["line"]-1]
                assert text[candidate["startColumn"]-1:candidate["endColumnExclusive"]-1]==candidate["expectedText"],candidate
                assert not candidate["automaticEdit"] and not candidate["preprocessorOriginVerified"],candidate
        ranged_expr=call("dm_get_type_move_expressions",path="/datum/type_move_source",destinationPath="/datum/type_move_destination_parent/moved",limit=100,expectedRevision=move["revision"],includeSourceRanges=True)
        expression_ranges=ranged_expr["sourceRanges"]
        assert expression_ranges["verified"]+expression_ranges["reviewOnly"]==len(ranged_expr["references"]["items"]),expression_ranges
        for item in expression_ranges["items"]:
            candidate=item["range"]
            row=ranged_expr["references"]["items"][item["pageIndex"]]
            if row["kind"]=="local_type":
                assert candidate["status"]=="verified_source_candidate" and candidate["declarationSymbolId"],candidate
            if candidate["status"]=="verified_source_candidate":
                assert candidate["expectedText"]==row["referencedPath"] and candidate["newText"]==row["projectedPath"],candidate
        import hashlib
        original_move_bytes=(root/"other.dm").read_bytes()
        staged_move=call("dm_prepare_type_move_text_plan",path="/datum/type_move_source",destinationPath="/datum/type_move_destination_parent/moved",expectedRevision=move["revision"])
        assert staged_move["status"]=="partial_text_candidates" and not staged_move["safeToApply"] and not staged_move["writesPerformed"],staged_move
        assert not staged_move["complete"] and not staged_move["mapsInspected"] and not staged_move["allDeclarationReopeningsVerified"],staged_move
        assert len(staged_move["inventories"])==4 and staged_move["edits"],staged_move
        for inventory in staged_move["inventories"]:
            assert inventory["verified"]+inventory["reviewOnly"]==inventory["pageItems"],inventory
            assert inventory["unvisitedObserved"]==inventory["totalObserved"]-inventory["pageItems"],inventory
            assert inventory["unvisitedObserved"]>=inventory["omittedByInventoryCap"],inventory
        assert not staged_move["allObservedRowsVerified"],staged_move
        parent_proposal=next(row for row in staged_move["inheritanceReview"] if row["path"]=="/datum/type_move_source")
        assert parent_proposal["proposedAssignment"]=="parent_type = /datum" and not parent_proposal["staged"],parent_proposal
        assert parent_proposal["anchor"] is not None and len(parent_proposal["anchorSha256"])==64,parent_proposal
        staged_dependencies=next(i for i in staged_move["inventories"] if i["kind"]=="type_move_dependencies")
        assert staged_dependencies["verified"]>=3 and staged_dependencies["pagesInspected"]==1,staged_dependencies
        for name in ("external_link","internal_link","consume_move","parent_type"):
            candidate=typed_by_name[name]
            assert any(all(edit[k]==candidate[k] for k in ("file","line","startColumn","endColumnExclusive","expectedText","newText","symbolId")) for edit in staged_move["edits"]),staged_move
        direct_constant_edits=[e for e in staged_move["edits"] if "var/move_constant_path =" in (root/e["file"]).read_text(encoding="utf-8").splitlines()[e["line"]-1]]
        assert len(direct_constant_edits)==1,staged_move
        assert direct_constant_edits[0]["expectedText"]=="/datum/type_move_source/child",direct_constant_edits
        assert direct_constant_edits[0]["newText"]=="/datum/type_move_destination_parent/moved/child",direct_constant_edits
        list_edits=[e for e in staged_move["edits"] if "var/list/move_constant_paths =" in (root/e["file"]).read_text(encoding="utf-8").splitlines()[e["line"]-1]]
        assert len(list_edits)==3,list_edits
        assert [e["expectedText"] for e in sorted(list_edits,key=lambda e:e["startColumn"])]==["/datum/type_move_source","/datum/type_move_source/child","/datum/type_move_source"],list_edits
        assoc_edits=[e for e in staged_move["edits"] if "var/list/move_associative_paths =" in (root/e["file"]).read_text(encoding="utf-8").splitlines()[e["line"]-1]]
        assert len(assoc_edits)==4,assoc_edits
        assert [e["expectedText"] for e in sorted(assoc_edits,key=lambda e:e["startColumn"])]==["/datum/type_move_source","/datum/type_move_source/child","/datum/type_move_source/child","/datum/type_move_source"],assoc_edits
        assert not any("var/move_path_string =" in (root/e["file"]).read_text(encoding="utf-8").splitlines()[e["line"]-1] for e in staged_move["edits"]),staged_move
        for file in staged_move["files"]:
            before=(root/file["file"]).read_bytes()
            lines=before.splitlines(keepends=True)
            selected=[e for e in staged_move["edits"] if e["file"]==file["file"]]
            for edit in sorted(selected,key=lambda e:(e["line"],e["startColumn"]),reverse=True):
                index=edit["line"]-1
                a,b=edit["startColumn"]-1,edit["endColumnExclusive"]-1
                assert lines[index][a:b]==edit["expectedText"].encode("ascii"),edit
                lines[index]=lines[index][:a]+edit["newText"].encode("ascii")+lines[index][b:]
            assert hashlib.sha256(before).hexdigest()==file["beforeSha256"],file
            assert hashlib.sha256(b"".join(lines)).hexdigest()==file["afterSha256"],file
        assert (root/"other.dm").read_bytes()==original_move_bytes
        reopening_plan=call("dm_prepare_type_move_text_plan",path="/datum/type_move_reopen_probe",destinationPath="/datum/type_move_reopen_new",expectedRevision=move["revision"])
        reopening=reopening_plan["headerEvidence"]
        assert reopening["status"]=="bounded_header_evidence" and not reopening["complete"] and not reopening["safeToApply"],reopening
        assert reopening["totalObserved"]==3 and reopening["retained"]==3,reopening
        assert reopening["priorityFiles"]>=2 and reopening["priorityFilesScanned"]==reopening["priorityFiles"],reopening
        assert not reopening["priorityLimited"],reopening
        confirmed=[row for row in reopening["items"] if row["status"]=="active_absolute_header"]
        assert len(confirmed)==2 and reopening["additionalActiveHeaders"]==1,reopening
        assert {Path(row["location"]["file"]).name for row in confirmed}=={"probe.dm","other.dm"},reopening
        assert all(row["path"]=="/datum/type_move_reopen_probe" and row["projectedPath"]=="/datum/type_move_reopen_new" for row in confirmed),reopening
        assert not reopening_plan["allDeclarationReopeningsVerified"] and reopening_plan["headerCandidates"]==2,reopening_plan
        assert len(reopening_plan["edits"])==2 and reopening_plan["duplicateObservations"]>=1,reopening_plan
        for row in confirmed:
            file=Path(row["location"]["file"]).name
            assert row["sha256"]==hashlib.sha256((root/file).read_bytes()).hexdigest(),row
            edit=next(e for e in reopening_plan["edits"] if e["file"]==file and e["line"]==row["location"]["line"])
            assert edit["expectedText"]==row["path"] and edit["newText"]==row["projectedPath"],edit
        inactive=next(row for row in reopening["items"] if row["status"]=="review_only")
        assert not any(e["file"]==Path(inactive["location"]["file"]).name and e["line"]==inactive["location"]["line"] for e in reopening_plan["edits"]),reopening_plan
        absolute_member_trial=call("dm_prepare_type_move_text_plan",path="/datum/type_move_absolute_members",destinationPath="/datum/type_move_absolute_members_new",expectedRevision=move["revision"],semanticCheck=True)
        assert absolute_member_trial["memberCandidates"]==5,absolute_member_trial
        assert absolute_member_trial["headerEvidence"]["memberVerified"]==5,absolute_member_trial
        member_typed=next(i for i in absolute_member_trial["inventories"] if i["kind"]=="type_move_dependencies")
        assert member_typed["allObservedRowsVerified"] and member_typed["totalObserved"]==6,member_typed
        assert {e["name"] for e in absolute_member_trial["coveredImplicitDependencies"]}=={"absolute_member_self","absolute_member_link"},absolute_member_trial
        from collections import Counter
        member_edit_lines=Counter((e["file"],e["line"]) for e in absolute_member_trial["edits"])
        assert 2 in member_edit_lines.values() and 3 in member_edit_lines.values(),absolute_member_trial
        absolute_constants=next(i for i in absolute_member_trial["inventories"] if i["kind"]=="type_move_constants")
        assert absolute_constants["verified"]==1,absolute_constants
        assert absolute_member_trial["allObservedRowsAccountedFor"],absolute_member_trial
        assert {m["kind"] for m in absolute_member_trial["headerEvidence"]["memberItems"]}=={"procedure","field"},absolute_member_trial
        assert absolute_member_trial["semantic"]["status"]=="observed_type_shape_consistent",absolute_member_trial
        multiline_trial=call("dm_prepare_type_move_text_plan",path="/datum/type_move_multiline",destinationPath="/datum/type_move_multiline_new",expectedRevision=move["revision"],semanticCheck=True)
        multiline_dependencies=next(i for i in multiline_trial["inventories"] if i["kind"]=="type_move_dependencies")
        assert multiline_dependencies["totalObserved"]==3 and multiline_dependencies["allObservedRowsVerified"],multiline_trial
        assert multiline_trial["semantic"]["status"]=="observed_type_shape_consistent",multiline_trial
        multiline_edits=[e for e in multiline_trial["edits"] if "multiline" in e["expectedText"]]
        assert len(multiline_edits)==4 and len({(e["file"],e["line"]) for e in multiline_edits})==4,multiline_trial
        for e in multiline_edits:
            physical=(root/e["file"]).read_text(encoding="utf-8").splitlines()[e["line"]-1]
            assert physical[e["startColumn"]-1:e["endColumnExclusive"]-1]==e["expectedText"],e
        defaults_trial=call("dm_prepare_type_move_text_plan",path="/datum/type_move_defaults",destinationPath="/datum/type_move_defaults_new",expectedRevision=move["revision"],semanticCheck=True)
        defaults_dependencies=next(i for i in defaults_trial["inventories"] if i["kind"]=="type_move_dependencies")
        assert defaults_dependencies["totalObserved"]==4 and defaults_dependencies["allObservedRowsVerified"],defaults_trial
        assert defaults_trial["semantic"]["status"]=="observed_type_shape_consistent",defaults_trial
        assert len(defaults_trial["edits"])==5,defaults_trial
        assert all("=" not in e["expectedText"] and "=" not in e["newText"] for e in defaults_trial["edits"]),defaults_trial
        multiline_literal=call("dm_prepare_type_move_text_plan",path="/datum/type_move_multiline_literal",destinationPath="/datum/type_move_multiline_literal_new",expectedRevision=move["revision"],semanticCheck=True)
        literal_inventory=next(i for i in multiline_literal["inventories"] if i["kind"]=="type_move_constants")
        assert literal_inventory["totalObserved"]==1 and literal_inventory["allObservedRowsVerified"],multiline_literal
        assert len(multiline_literal["edits"])==4 and len({(e["file"],e["line"]) for e in multiline_literal["edits"]})==4,multiline_literal
        assert multiline_literal["semantic"]["status"]=="observed_type_shape_consistent",multiline_literal
        for e in multiline_literal["edits"]:
            physical=(root/e["file"]).read_text(encoding="utf-8").splitlines()[e["line"]-1]
            assert physical[e["startColumn"]-1:e["endColumnExclusive"]-1]==e["expectedText"],e
        relative_trial=call("dm_prepare_type_move_text_plan",path="/datum/type_move_relative",destinationPath="/datum/type_move_relative_new",expectedRevision=move["revision"],semanticCheck=True)
        assert relative_trial["semantic"]["status"]=="observed_type_shape_consistent",relative_trial
        assert relative_trial["allObservedRowsAccountedFor"] and len(relative_trial["edits"])==1,relative_trial
        assert {e["path"] for e in relative_trial["coveredRelativeHeaders"]}=={"/datum/type_move_relative/child","/datum/type_move_relative/child/grandchild"},relative_trial
        assert relative_trial["headerEvidence"]["relativeVerified"]==2,relative_trial
        tabs_trial=call("dm_prepare_type_move_text_plan",path="/datum/type_move_relative_tabs",destinationPath="/datum/type_move_relative_tabs_new",expectedRevision=move["revision"],semanticCheck=True)
        assert tabs_trial["semantic"]["status"]=="observed_type_shape_consistent",tabs_trial
        assert tabs_trial["allObservedRowsAccountedFor"] and len(tabs_trial["edits"])==1,tabs_trial
        assert tabs_trial["headerEvidence"]["relativeVerified"]==2,tabs_trial
        assert {e["path"] for e in tabs_trial["coveredRelativeHeaders"]}=={"/datum/type_move_relative_tabs/child","/datum/type_move_relative_tabs/child/grandchild"},tabs_trial
        relative_root=call("dm_prepare_type_move_text_plan",path="/datum/type_move_relative/child",destinationPath="/datum/type_move_relative/renamed_child",expectedRevision=move["revision"],semanticCheck=True)
        assert relative_root["semantic"]["status"]=="observed_type_shape_consistent",relative_root
        assert relative_root["allObservedRowsAccountedFor"] and relative_root["relativeHeaderCandidates"]==1,relative_root
        assert len(relative_root["edits"])==1 and relative_root["edits"][0]["expectedText"]=="child" and relative_root["edits"][0]["newText"]=="renamed_child",relative_root
        assert relative_root["headerEvidence"]["activeAbsoluteHeaders"]==0,relative_root
        assert len(relative_root["coveredRelativeHeaders"])==1 and relative_root["coveredRelativeHeaders"][0]["status"]=="covered_by_relative_ancestor",relative_root
        assert relative_root["coveredRelativeHeaders"][0]["projectedPath"]=="/datum/type_move_relative/renamed_child/grandchild",relative_root
        cross_relative=call("dm_prepare_type_move_text_plan",path="/datum/type_move_relative/child",destinationPath="/datum/type_move_relative_tabs/renamed_child",expectedRevision=move["revision"])
        assert cross_relative["status"]=="review_only" and not cross_relative["writesPerformed"],cross_relative
        reopened_trial=call("dm_prepare_type_move_text_plan",path="/datum/type_move_reopen_probe",destinationPath="/datum/type_move_reopen_new",expectedRevision=move["revision"],semanticCheck=True)
        assert reopened_trial["semantic"]["status"]=="observed_type_shape_consistent",reopened_trial
        assert not reopened_trial["writesPerformed"] and not reopened_trial["semantic"]["workspaceWritesPerformed"],reopened_trial
        isolated_map_bytes=(root/"type_move_isolated.dmm").read_bytes()
        isolated_move=call("dm_prepare_type_move_text_plan",path="/datum/type_move_isolated",destinationPath="/datum/type_move_isolated_new",expectedRevision=move["revision"],semanticCheck=True,includeMaps=True)
        assert isolated_move["status"]=="partial_text_candidates",isolated_move
        isolated_report=isolated_move["semantic"]
        assert isolated_report["status"]=="observed_type_shape_consistent",isolated_report
        joint=isolated_report["projectMaps"]
        assert joint["status"]=="observed_joint_shape_consistent" and joint["performed"],joint
        assert joint["mapFiles"]==1 and joint["mapEdits"]==2 and joint["projectedTargets"]==1 and joint["unresolvedTargets"]==0,joint
        assert isolated_move["projectPlan"]["jointSemanticCheck"] and not isolated_move["projectPlan"]["safeToApply"],isolated_move
        assert (root/"type_move_isolated.dmm").read_bytes()==isolated_map_bytes,joint
        isolated_dependencies=next(i for i in isolated_move["inventories"] if i["kind"]=="type_move_dependencies")
        assert isolated_dependencies["totalObserved"]==21 and isolated_dependencies["verified"]==21,isolated_dependencies
        assert isolated_dependencies["pagesInspected"]==2 and isolated_dependencies["nextOffset"] is None,isolated_dependencies
        assert isolated_dependencies["unvisitedObserved"]==0 and isolated_dependencies["allObservedRowsInspected"],isolated_dependencies
        assert isolated_dependencies["allObservedRowsVerified"],isolated_dependencies
        assert len(isolated_move["edits"])==26,isolated_move
        isolated_constants=next(i for i in isolated_move["inventories"] if i["kind"]=="type_move_constants")
        # Folded typed nulls are implicit dependencies, not literal initializer edits.
        assert isolated_constants["totalObserved"]==20 and isolated_constants["verified"]==2 and isolated_constants["reviewOnly"]==18,isolated_constants
        assert isolated_constants["allObservedRowsInspected"] and not isolated_constants["allObservedRowsVerified"],isolated_constants
        covered=isolated_move["coveredImplicitDependencies"]
        assert len(covered)==18 and isolated_move["allObservedRowsAccountedFor"],isolated_move
        assert {r["name"] for r in covered}=={f"isolated_link_{i}" for i in range(18)},covered
        assert all(r["status"]=="covered_by_verified_declaration" and not r["additionalEditRequired"] for r in covered),covered
        isolated_constant_rows=call("dm_get_type_move_constants",path="/datum/type_move_isolated",destinationPath="/datum/type_move_isolated_new",limit=100,expectedRevision=move["revision"])
        assert isolated_constant_rows["kindCounts"]=={"constant_typepath":2,"typed_null":18},isolated_constant_rows
        assert {r["name"] for r in isolated_constant_rows["references"]["items"] if r["kind"]=="constant_typepath"}=={"isolated_literal","isolated_associative"},isolated_constant_rows
        combined_edits=[e for e in isolated_move["edits"] if "proc/consume_isolated(" in (root/e["file"]).read_text(encoding="utf-8").splitlines()[e["line"]-1]]
        assert len(combined_edits)==2 and len({(e["file"],e["line"]) for e in combined_edits})==1,isolated_move
        first,second=sorted(combined_edits,key=lambda e:e["startColumn"])
        assert first["endColumnExclusive"]<=second["startColumn"],combined_edits
        assert first["expectedText"]=="datum/type_move_isolated" and second["expectedText"]=="/datum/type_move_isolated",combined_edits
        local_edit=next(e for e in isolated_move["edits"] if "isolated_local" in (root/e["file"]).read_text(encoding="utf-8").splitlines()[e["line"]-1])
        return_edit=next(e for e in isolated_move["edits"] if "return_isolated_move" in (root/e["file"]).read_text(encoding="utf-8").splitlines()[e["line"]-1])
        assert local_edit["expectedText"]==return_edit["expectedText"]=="/datum/type_move_isolated",isolated_move
        assert local_edit["newText"]==return_edit["newText"]=="/datum/type_move_isolated_new",isolated_move
        assert isolated_report["inputsCovered"] and isolated_report["movedBaselineTypes"]==1,isolated_report
        assert isolated_report["parentMismatches"]==0 and isolated_report["memberInventoryMismatches"]==0,isolated_report
        assert isolated_report["fieldTypeMismatches"]==0 and isolated_report["procedureSignatureMismatches"]==0 and isolated_report["procedureParentTargetMismatches"]==0,isolated_report
        assert isolated_report["effectiveFieldMismatches"]==0 and isolated_report["effectiveProcedureMismatches"]==0,isolated_report
        assert isolated_report["bodyBindingMismatches"]==0,isolated_report
        assert isolated_report["constantPathMismatches"]==0,isolated_report
        assert isolated_report["constantCoverage"]["baselineLiteralPathFields"]>=2,isolated_report
        # Both parents expose the same member names. Moving the leaf must
        # nevertheless report changed lookup targets (including the field
        # declaration owner despite its preserved local value override).
        binding_move=call("dm_prepare_type_move_text_plan",path="/datum/type_move_binding_base/leaf",destinationPath="/datum/type_move_binding_destination/leaf",expectedRevision=move["revision"],semanticCheck=True)
        binding_parent=next(row for row in binding_move["inheritanceReview"] if row["path"]=="/datum/type_move_binding_base/leaf")
        assert binding_parent["proposedAssignment"]=="parent_type = /datum/type_move_binding_base",binding_parent
        assert not binding_parent["staged"] and not binding_parent["automaticEdit"],binding_parent
        binding_report=binding_move["semantic"]
        assert binding_report["status"]=="type_shape_mismatch_observed",binding_report
        assert binding_report["effectiveFieldMismatches"]>=1 and binding_report["effectiveProcedureMismatches"]>=1,binding_report
        assert binding_report["bodyBindingMismatches"]>=1,binding_report
        assert binding_report["bodyCallMismatches"]>=1 and binding_report["bodyFieldMismatches"]>=1,binding_report
        changed_call=next(row for row in binding_report["bodyCallChanges"] if row["procedure"]=="read_binding")
        assert changed_call["expected"]["target"]["owner"]=="/datum/type_move_binding_base",changed_call
        assert changed_call["actual"]["target"]["owner"]=="/datum/type_move_binding_destination",changed_call
        changed_field=next(row for row in binding_report["bodyFieldChanges"] if row["procedure"]=="read_binding")
        assert changed_field["expected"]["declarationOwner"]=="/datum/type_move_binding_base",changed_field
        assert changed_field["actual"]["declarationOwner"]=="/datum/type_move_binding_destination",changed_field
        assert any(row["path"]=="/datum/type_move_binding_destination/leaf" and "read_binding" in row["changedMembers"] for row in binding_report["bodyBindingChanges"]),binding_report
        assert any(row["path"]=="/datum/type_move_binding_destination/leaf" and "inherited_move_value" in row["changedMembers"] for row in binding_report["effectiveFieldChanges"]),binding_report
        assert any(row["path"]=="/datum/type_move_binding_destination/leaf" and "inherited_move_proc" in row["changedMembers"] for row in binding_report["effectiveProcedureChanges"]),binding_report
        assert not binding_report["safeToApply"] and not binding_report["workspaceWritesPerformed"],binding_report
        preservation_trial=binding_report["inheritanceTrial"]
        assert preservation_trial["status"]=="compared" and len(preservation_trial["proposedInsertions"])==1,preservation_trial
        assert preservation_trial["proposedInsertions"][0]["assignment"]=="parent_type = /datum/type_move_binding_base",preservation_trial
        trial_file=preservation_trial["files"][0]
        staged_file=next(f for f in binding_move["files"] if f["file"]==trial_file["file"])
        assert trial_file["pathOnlySha256"]==staged_file["afterSha256"],preservation_trial
        assert trial_file["afterSha256"]!=trial_file["pathOnlySha256"] and trial_file["afterBytes"]>trial_file["beforeBytes"],preservation_trial
        assert trial_file["insertions"]==1,preservation_trial
        assert hashlib.sha256((root/trial_file["file"]).read_bytes()).hexdigest()==staged_file["beforeSha256"],preservation_trial
        preserved=preservation_trial["comparison"]
        assert preserved["parentMismatches"]==0 and preserved["effectiveProcedureMismatches"]==0,preserved
        assert preserved["bodyBindingMismatches"]==0,preserved
        assert preserved["status"]=="observed_type_shape_consistent",preserved
        assert preserved["memberInventoryMismatches"]==0 and preserved["fieldTypeMismatches"]==0 and preserved["effectiveFieldMismatches"]==0,preserved
        assert preserved["bodyCallMismatches"]==0 and preserved["bodyFieldMismatches"]==0,preserved
        assert not any("inherited_move_value" in row["changedMembers"] for row in preserved["effectiveFieldChanges"]),preserved
        assert not preservation_trial["safeToApply"] and not preservation_trial["workspaceWritesPerformed"],preservation_trial
        assert not isolated_report["safeToApply"] and not isolated_report["workspaceWritesPerformed"],isolated_report
        incomplete_move=call("dm_prepare_type_move_text_plan",path="/datum/type_move_source",destinationPath="/datum/type_move_destination_parent/moved",expectedRevision=move["revision"],semanticCheck=True)
        assert incomplete_move["semantic"]["status"] in ("type_shape_mismatch_observed","modified_parse_errors"),incomplete_move
        assert not incomplete_move["semantic"]["safeToApply"] and not incomplete_move["semantic"]["workspaceWritesPerformed"],incomplete_move
        if incomplete_move["semantic"]["status"]=="type_shape_mismatch_observed":
            report=incomplete_move["semantic"]
            # Supported typed dependencies should now retain their projected
            # metadata. The complex move is still incomplete (reopenings,
            # inheritance, constants and map paths are not migrated).
            assert not any(row["path"]=="/datum/type_move_destination_parent" and "external_link" in row["changedMembers"] for row in report["fieldTypeChanges"]),report
            assert not any(row["path"]=="/datum/type_move_destination_parent" and "consume_move" in row["changedMembers"] for row in report["signatureChanges"]),report
            assert not any(row["path"]=="/datum/type_move_external" for row in report["parentChanges"]),report
        assert (root/"other.dm").read_bytes()==original_move_bytes
        rejected_move=call("dm_prepare_type_move_text_plan",path="/datum/type_move_source",destinationPath="/datum/type_move_conflict",expectedRevision=move["revision"])
        assert rejected_move["status"]=="conflicts_detected" and not rejected_move["edits"] and not rejected_move["writesPerformed"],rejected_move
        constants=call("dm_get_type_move_constants",path="/datum/type_move_source",destinationPath="/datum/type_move_destination_parent/moved",limit=100,expectedRevision=move["revision"])
        assert not constants["complete"] and not constants["writesPerformed"],constants
        const_rows=constants["references"]["items"]
        direct_const=[r for r in const_rows if r["name"]=="move_constant_path"]
        assert len(direct_const)==1 and direct_const[0]["kind"]=="constant_typepath",constants
        assert direct_const[0]["projectedPath"]=="/datum/type_move_destination_parent/moved/child" and direct_const[0]["targetResolved"],constants
        assert direct_const[0]["directFoldedPrefab"] and direct_const[0]["declarationSymbolId"],direct_const
        list_const=[r for r in const_rows if r["name"]=="move_constant_paths"]
        assert {r["referencedPath"] for r in list_const}=={"/datum/type_move_source","/datum/type_move_source/child"},constants
        assert len(list_const)==2 and not any(r["name"]=="move_path_string" for r in const_rows),constants
        assert all(r["literalPathShape"]==["/datum/type_move_source",["/datum/type_move_source/child","/datum/type_move_source"]] for r in list_const),list_const
        assoc_const=[r for r in const_rows if r["name"]=="move_associative_paths"]
        assert len(assoc_const)==2 and all(r["literalPathShape"]==[
            {"key":"/datum/type_move_source","value":"/datum/type_move_source/child"},
            {"key":"/datum/type_move_source/child","value":["/datum/type_move_source"]}] for r in assoc_const),assoc_const
        assert all(not r["sourceSpellingVerified"] for r in const_rows),constants
        const_page=call("dm_get_type_move_constants",path="/datum/type_move_source",destinationPath="/datum/type_move_destination_parent/moved",offset=1,limit=1,expectedRevision=constants["revision"])
        assert const_page["references"]["items"]==const_rows[1:2],const_page
        map_move=call("dm_get_type_move_map_references",file="type_move.dmm",path="/datum/type_move_source",destinationPath="/datum/type_move_destination_parent/moved",limit=100,expectedRevision=move["revision"])
        assert not map_move["complete"] and not map_move["writesPerformed"] and not map_move["scanLimited"],map_move
        assert map_move["matchingPrefabs"]==3 and map_move["matchingDictionaryEntries"]==2,map_move
        assert map_move["placedObjectsAffected"]==4 and map_move["unusedMatchingPrefabs"]==1,map_move
        assert map_move["matchingPrefabsWithOverrides"]==1 and map_move["unknownTypesOnPage"]==0,map_move
        map_rows=map_move["references"]["items"]
        assert [(r["key"],r["prefabIndex"],r["placementCount"]) for r in map_rows]==[("a",0,2),("a",1,2),("c",0,0)],map_move
        assert map_rows[0]["requiresOverrideReview"] and map_rows[2]["unused"],map_move
        assert map_rows[1]["projectedPath"]=="/datum/type_move_destination_parent/moved/child",map_move
        ranged_map=call("dm_get_type_move_map_references",file="type_move.dmm",path="/datum/type_move_source",destinationPath="/datum/type_move_destination_parent/moved",limit=100,expectedRevision=move["revision"],expectedSha256=map_move["sha256"],includeSourceRanges=True)
        ranges=ranged_map["sourceRanges"]
        assert ranges["status"]=="bounded_map_source_ranges" and ranges["verified"]==3 and ranges["reviewOnly"]==0,ranged_map
        map_bytes=(root/"type_move.dmm").read_bytes()
        for row in ranges["items"]:
            assert map_bytes[row["startByte"]:row["endByteExclusive"]].decode("ascii")==row["expectedText"],row
            assert row["sha256"]==hashlib.sha256(map_bytes).hexdigest() and not row["automaticEdit"],row
        assert [(row["key"],row["prefabIndex"]) for row in ranges["items"]]==[("a",0),("a",1),("c",0)],ranges
        assert not ranges["safeToApply"] and not ranges["writesPerformed"],ranges
        trial_map=call("dm_get_type_move_map_references",file="type_move.dmm",path="/datum/type_move_source",destinationPath="/datum/type_move_destination_parent/moved",limit=100,expectedRevision=move["revision"],expectedSha256=map_move["sha256"],semanticCheck=True)
        map_trial=trial_map["mapTrial"]
        assert map_trial["status"]=="observed_map_shape_consistent" and map_trial["edits"]==3,map_trial
        assert map_trial["beforeSha256"]==map_move["sha256"] and map_trial["afterSha256"]!=map_trial["beforeSha256"],map_trial
        assert map_trial["baseline"]["projectedPrefabs"]==3 and map_trial["actual"]["projectedPrefabs"]==0,map_trial
        assert not map_trial["differences"] and not map_trial["workspaceWritesPerformed"] and not map_trial["safeToApply"],map_trial
        assert not map_trial["overridesMigrated"] and (root/"type_move.dmm").read_bytes()==map_bytes,map_trial
        trial_partial=call("dm_get_type_move_map_references",file="type_move.dmm",path="/datum/type_move_source",destinationPath="/datum/type_move_destination_parent/moved",limit=1,expectedRevision=move["revision"],semanticCheck=True)
        assert trial_partial["mapTrial"]["reason"]=="complete_bounded_prefab_inventory_required",trial_partial
        map_page=call("dm_get_type_move_map_references",file="type_move.dmm",path="/datum/type_move_source",destinationPath="/datum/type_move_destination_parent/moved",offset=1,limit=1,expectedRevision=map_move["revision"],expectedSha256=map_move["sha256"])
        assert map_page["references"]["items"]==map_rows[1:2],map_page
        overrides=call("dm_get_type_move_map_references",file="type_move_overrides.dmm",path="/datum/type_move_source",destinationPath="/datum/type_move_destination_parent/moved",limit=100,expectedRevision=move["revision"],overrideValues=True)
        assert overrides["referenceKind"]=="override_values" and not overrides["scanLimited"],overrides
        assert overrides["affectedOverrideValues"]==3 and overrides["references"]["totalObserved"]==4,overrides
        override_rows=overrides["references"]["items"]
        assert all(r["targetResolved"] and not r["sourceSpellingVerified"] for r in override_rows),overrides
        assert sum(r["externalPrefab"] for r in override_rows)==3 and sum(r["unused"] for r in override_rows)==1,overrides
        assert all(r["placementCount"]==(0 if r["unused"] else 2) for r in override_rows),overrides
        assert {r["path"] for r in override_rows if r["overrideName"]=="nested_links"}=={"/datum/type_move_source","/datum/type_move_source/child"},overrides
        assert not any(r["overrideName"]=="string_link" for r in override_rows),overrides
        override_ranges=call("dm_get_type_move_map_references",file="type_move_overrides.dmm",path="/datum/type_move_source",destinationPath="/datum/type_move_destination_parent/moved",limit=100,expectedRevision=move["revision"],overrideValues=True,includeSourceRanges=True)
        assert override_ranges["sourceRanges"]["verified"]==4,override_ranges
        original_overrides=(root/"type_move_overrides.dmm").read_bytes()
        physical=[e for row in override_ranges["sourceRanges"]["items"] for e in [row]+row["additionalRanges"]]
        assert len(physical)==5,physical
        for e in physical:
            assert original_overrides[e["startByte"]:e["endByteExclusive"]].decode("ascii")==e["expectedText"],e
        assert all(not e["automaticEdit"] for e in override_ranges["sourceRanges"]["items"]),override_ranges
        override_trial_response=call("dm_get_type_move_map_references",file="type_move_overrides.dmm",path="/datum/type_move_source",destinationPath="/datum/type_move_destination_parent/moved",limit=100,expectedRevision=move["revision"],overrideValues=True,semanticCheck=True)
        override_trial=override_trial_response["mapTrial"]
        assert override_trial["status"]=="observed_map_shape_consistent" and override_trial["overridesMigrated"],override_trial
        assert override_trial["inventoryRows"]==4 and override_trial["edits"]==5,override_trial
        assert override_trial["baseline"]["projectedOverrideValues"]==3 and override_trial["baseline"]["projectedPrefabs"]==0,override_trial
        assert override_trial["baseline"]["dictionarySha256"]==override_trial["actual"]["dictionarySha256"],override_trial
        assert not override_trial["workspaceWritesPerformed"] and (root/"type_move_overrides.dmm").read_bytes()==original_overrides,override_trial
        combined_map=call("dm_get_type_move_map_references",file="type_move_overrides.dmm",path="/datum/type_move_source",destinationPath="/datum/type_move_destination_parent/moved",limit=100,expectedRevision=move["revision"],semanticCheck=True,combined=True)
        combined_trial=combined_map["mapTrial"]
        assert combined_trial["status"]=="observed_map_shape_consistent" and combined_trial["combined"],combined_trial
        assert combined_trial["prefabRows"]==1 and combined_trial["overrideRows"]==4 and combined_trial["edits"]==6,combined_trial
        assert combined_trial["baseline"]["projectedPrefabs"]==1 and combined_trial["baseline"]["projectedOverrideValues"]==3,combined_trial
        assert not combined_trial["differences"] and not combined_trial["workspaceWritesPerformed"],combined_trial
        assert (root/"type_move_overrides.dmm").read_bytes()==original_overrides,combined_trial
        project_move=call("dm_prepare_type_move_text_plan",path="/datum/type_move_source",destinationPath="/datum/type_move_destination_parent/moved",expectedRevision=move["revision"],includeMaps=True)
        project=project_move["projectPlan"]
        assert project["status"]=="bounded_project_candidates" and project["affectedMaps"]==2 and project["mapEditCount"]==9,project
        assert project["mapsInspected"] and not project["jointSemanticCheck"] and not project["safeToApply"],project
        project_files={f["file"]:f for f in project["files"]}
        assert project_files["type_move.dmm"]["beforeSha256"]==map_move["sha256"],project
        assert project_files["type_move_overrides.dmm"]["afterSha256"]==combined_trial["afterSha256"],project
        assert (root/"type_move.dmm").read_bytes()==map_bytes and (root/"type_move_overrides.dmm").read_bytes()==original_overrides,project
        assert not overrides["complete"] and not overrides["writesPerformed"] and not overrides["safeToApply"],overrides
        override_page=call("dm_get_type_move_map_references",file="type_move_overrides.dmm",path="/datum/type_move_source",destinationPath="/datum/type_move_destination_parent/moved",offset=1,limit=1,expectedRevision=overrides["revision"],expectedSha256=overrides["sha256"],overrideValues=True)
        assert override_page["references"]["items"]==override_rows[1:2],override_page
        stale_map=call("dm_get_type_move_map_references",file="type_move.dmm",path="/datum/type_move_source",destinationPath="/datum/type_move_destination_parent/moved",expectedSha256="0"*64)
        assert "error" in stale_map,stale_map
        signature=call("dm_prepare_signature_change",path="/",name="boundary_add",newOrder=[1,0],limit=100)
        assert not signature["complete"] and not signature["safeToApply"] and not signature["writesPerformed"],signature
        assert signature["orderChanged"] and signature["newOrder"]==[1,0],signature
        assert [p["newIndex"] for p in signature["parameters"]]==[1,0],signature
        assert signature["parameters"][1]["hasDefault"],signature
        assert signature["signatureFamily"]["total"]==0,signature
        effects=call("dm_prepare_signature_change",path="/",name="signature_effect_target",newOrder=[1,0],limit=100)
        by_source={row["call"]["source"]["name"]:row for row in effects["calls"]["items"]}
        mutation=by_source["signature_effect_mutation"]
        assert mutation["boundary"]["arguments"][0]["effects"]["hasMutation"],mutation
        assert mutation["argumentOrderEvidence"]["items"][0]["reason"]=="syntactic_read_write_overlap",mutation
        assert mutation["argumentOrderEvidence"]["items"][0]["overlappingLabels"]==["i"],mutation
        nested=by_source["signature_effect_nested"]
        assert nested["boundary"]["arguments"][0]["effects"]["hasCall"],nested
        assert nested["argumentOrderEvidence"]["status"]=="review_required",nested
        literal=by_source["signature_effect_literal"]
        assert literal["argumentOrderEvidence"]["status"]=="no_explicit_effect_observed",literal
        ranged=call("dm_prepare_signature_change",path="/",name="signature_effect_target",newOrder=[1,0],limit=100,includeSourceRanges=True)
        ranges=ranged["sourceRanges"]
        assert not ranges["complete"] and not ranges["writesPerformed"],ranges
        declaration=ranges["declaration"]
        assert declaration["status"]=="verified_source_candidate" and declaration["expectedText"]=="a,b",ranges
        assert [s["text"] for s in declaration["slots"]]==["a","b"],declaration
        range_by_source={ranged["calls"]["items"][r["pageIndex"]]["call"]["source"]["name"]:r["range"] for r in ranges["calls"]}
        literal_range=range_by_source["signature_effect_literal"]
        assert literal_range["status"]=="verified_source_candidate" and literal_range["expectedText"]=="1,2",literal_range
        assert [s["text"] for s in literal_range["slots"]]==["1","2"],literal_range
        text_preview=call("dm_prepare_signature_change",path="/",name="signature_text_target",newOrder=[1,0],includeSourceRanges=True,limit=100)
        text_plan=text_preview["textPlan"]
        assert text_plan["status"]=="text_candidates_verified" and not text_plan["safeToApply"] and not text_plan["writesPerformed"],text_plan
        assert [(e["role"],e["expectedText"],e["newText"]) for e in text_plan["edits"]]==[("declaration","a,b","b, a"),("call_arguments","10,20","20, 10")],text_plan
        import hashlib
        original_signature_bytes=(root/"other.dm").read_bytes()
        expected_signature=original_signature_bytes.replace(b"signature_text_target(a,b)",b"signature_text_target(b, a)").replace(b"signature_text_target(10,20)",b"signature_text_target(20, 10)")
        assert text_plan["files"][0]["afterSha256"]==hashlib.sha256(expected_signature).hexdigest(),text_plan
        assert (root/"other.dm").read_bytes()==original_signature_bytes
        semantic_signature=call("dm_prepare_signature_change",path="/",name="signature_text_target",newOrder=[1,0],semanticCheck=True,limit=100)
        signature_report=semantic_signature["semantic"]
        assert signature_report["status"]=="observed_signature_consistent",signature_report
        assert signature_report["inputsCovered"] and signature_report["callInventoryMatches"] and signature_report["literalParameterMappingMatches"],signature_report
        literal_values=semantic_signature["calls"]["items"][0]["boundary"]["arguments"]
        assert [arg["literalValue"] for arg in literal_values]==[{"kind":"int","value":"10"},{"kind":"int","value":"20"}],literal_values
        assert len(signature_report["parameterChecks"])==2 and all(r["matches"] and r["beforeReferences"]==1 for r in signature_report["parameterChecks"]),signature_report
        assert not signature_report["complete"] and not signature_report["workspaceWritesPerformed"],signature_report
        assert (root/"other.dm").read_bytes()==original_signature_bytes
        unsafe_signature=call("dm_prepare_signature_change",path="/",name="signature_effect_target",newOrder=[1,0],semanticCheck=True,limit=100)
        assert unsafe_signature["semantic"]["status"]=="unsupported",unsafe_signature
        risky_plan=ranged["textPlan"]
        assert risky_plan["status"]=="partial_text_candidates" and len(risky_plan["reviewSites"])>=2,risky_plan
        assert not risky_plan["safeToApply"],risky_plan
        source_line=(root/literal_range["file"]).read_text(encoding="utf-8").splitlines()[literal_range["line"]-1]
        assert source_line[literal_range["startColumn"]-1:literal_range["endColumnExclusive"]-1]==literal_range["expectedText"],literal_range
        nested_range=range_by_source["signature_effect_nested"]
        assert nested_range["status"]=="verified_source_candidate" and [s["text"] for s in nested_range["slots"]]==["boundary_add(i,1)","i"],nested_range
        named_effect=by_source["signature_effect_named"]
        assert named_effect["boundary"]["arguments"][0]["effects"]["writes"]==["i"],named_effect
        assert named_effect["argumentOrderEvidence"]["status"]=="not_projected",named_effect
        assert effects["argumentEffectSummary"]["reviewSites"]==2,effects
        assert effects["argumentEffectSummary"]["inversionSites"]==3,effects
        defaults=call("dm_prepare_signature_change",path="/",name="signature_defaults",newOrder=[2,1,0])
        deps=defaults["parameterDependencies"]
        assert deps["newForwardDependencies"]==2 and deps["expressionsInspected"]==2,deps
        assert all(row["dependencies"][0]["newForwardDependency"] for row in deps["items"]),deps
        family=call("dm_prepare_signature_change",path="/datum/signature_base",name="signature_family",newOrder=[1,0])["signatureFamily"]
        assert family["total"]==2 and family["sameParameterShape"]==1,family
        by_owner={row["procedure"]["owner"]:row for row in family["items"]}
        assert by_owner["/datum/signature_child"]["candidateOrder"]==[1,0],family
        assert by_owner["/datum/signature_mismatch"]["candidateOrder"] is None,family
        assert all(row["relation"]=="descendant" for row in family["items"]),family
        child=call("dm_prepare_signature_change",path="/datum/signature_child",name="signature_family",newOrder=[1,0])["signatureFamily"]
        assert any(row["relation"]=="ancestor" and row["procedure"]["owner"]=="/datum/signature_base" for row in child["items"]),child
        assert signature["statusCounts"]["argument_order_review"]>=1,signature
        assert signature["statusCounts"]["omitted_argument_gap_review"]>=1,signature
        assert signature["statusCounts"]["named_labels_unchanged_review"]>=1,signature
        assert signature["statusCounts"]["opaque_or_mixed_arguments"]>=1,signature
        assert all(not row["automaticEdit"] for row in signature["calls"]["items"]),signature
        projection=next(row for row in signature["calls"]["items"] if row["status"]=="argument_order_review")
        assert projection["positionalProjection"]==[{"newSlot":0,"oldArgumentIndex":1},{"newSlot":1,"oldArgumentIndex":0}],projection
        signature_page=call("dm_prepare_signature_change",path="/",name="boundary_add",newOrder=[1,0],offset=1,limit=1,expectedRevision=signature["revision"])
        assert signature_page["calls"]["items"]==signature["calls"]["items"][1:2],signature_page
        arity=call("dm_prepare_signature_change",path="/",name="signature_effect_target",newOrder=[1,-1],addedParameters=["new_input"],limit=100)
        assert arity["arityChanged"] and arity["removedParameterIndices"]==[0],arity
        assert arity["parameters"][0]["newIndex"] is None and arity["addedParameters"][0]["newIndex"]==1,arity
        assert any(row["name"]=="a" and row["reason"]=="removed_parameter_use_candidate" for row in arity["bodyNameEvidence"]["items"]),arity
        arity_rows={row["call"]["source"]["name"]:row for row in arity["calls"]["items"]}
        dropped=arity_rows["signature_effect_mutation"]["arityEvidence"]["droppedArguments"]
        assert dropped[0]["oldParameterIndex"]==0 and dropped[0]["effects"]["hasMutation"],dropped
        assert arity_rows["signature_effect_named"]["arityEvidence"]["droppedArguments"][0]["oldParameterIndex"]==0,arity_rows
        assert arity_rows["signature_effect_literal"]["positionalProjection"]==[{"newSlot":0,"oldArgumentIndex":1}],arity_rows
        assert arity_rows["signature_effect_literal"]["arityEvidence"]["newParameterSlots"]==[1],arity_rows
        remove_dep=call("dm_prepare_signature_change",path="/",name="signature_defaults",newOrder=[1,2])
        assert remove_dep["parameterDependencies"]["removedDependencies"]==1,remove_dep
        invalid_add=call("dm_prepare_signature_change",path="/",name="boundary_add",newOrder=[0,-1],addedParameters=["a"])
        assert "error" in invalid_add,invalid_add
        invalid_signature=call("dm_prepare_signature_change",path="/",name="boundary_add",newOrder=[0,0])
        assert "error" in invalid_signature,invalid_signature
        named=call("dm_get_interprocedural_flow",path="/",name="boundary_named")
        assert named["calls"]["items"][0]["boundary"]["mappingStatus"]=="opaque_arguments",named
        named_labels=[arg["namedLabel"] for arg in named["calls"]["items"][0]["boundary"]["arguments"]]
        assert [v["name"] for v in named_labels]==["a","b"],named_labels
        assert [v["parameterIndices"] for v in named_labels]==[[0],[1]],named_labels
        assert all(v["resolution"]=="syntactic_candidate" for v in named_labels),named_labels
        assert all(arg["namedLabel"] is None for arg in b1["arguments"]),b1
        nested=call("dm_get_interprocedural_flow",path="/",name="boundary_nested")
        assert nested["calls"]["total"]==2 and nested["calls"]["items"][0]["boundary"]["mappingStatus"]=="opaque_arguments",nested
        forwarded=call("dm_get_interprocedural_flow",path="/datum/probe/child_a",name="probe_run")
        assert forwarded["calls"]["items"][0]["boundary"]["mappingStatus"]=="implicit_arguments",forwarded
        summary=call("dm_get_procedure_summary",path="/",name="summary_top",limit=100)
        assert summary["summary"]["status"]=="analyzed" and summary["summary"]["returnParameterIndices"]==[1,2],summary
        assert not summary["complete"] and summary["memoHits"]>=2 and summary["summaries"]["total"]==3,summary
        by_name={v["procedure"]["name"]:v for v in summary["summaries"]["items"]}
        assert by_name["summary_middle"]["returnParameterIndices"]==[1],summary
        assert by_name["summary_pick"]["returnParameterIndices"]==[0],summary
        assert all(not v["sideEffectsAnalyzed"] for v in by_name.values()),summary
        spage=call("dm_get_procedure_summary",path="/",name="summary_top",offset=1,limit=1,expectedRevision=summary["revision"])
        assert spage["summaries"]["items"]==summary["summaries"]["items"][1:2] and spage["summary"]==summary["summary"],spage
        overwrite=call("dm_get_procedure_summary",path="/",name="summary_overwrite")
        assert overwrite["summary"]["returnParameterIndices"]==[1],overwrite
        assert overwrite["summary"]["cfgDifferential"]["status"]=="equivalent",overwrite
        assert overwrite["summary"]["cfgDifferential"]["subset"]=="structured_scalar_v1",overwrite
        assert overwrite["summary"]["cfgDifferential"]["cfg"]["returnMask"]==overwrite["summary"]["cfgDifferential"]["ast"]["returnMask"],overwrite
        for proc,indices in (("summary_branch",[0]),("summary_join",[0,1,2]),("summary_early",[0,1,2]),
                             ("summary_guard",[0,1,2]),("summary_definite",[0,2,3]),("summary_reset",[3]),
                             ("summary_branch_call",[0,1,2]),("summary_nested",[0,1,2,3]),("summary_scoped",[1])):
            conditional=call("dm_get_procedure_summary",path="/",name=proc)
            assert conditional["summary"]["status"]=="analyzed" and conditional["summary"]["returnParameterIndices"]==indices,conditional
        for proc in ("summary_branch","summary_join","summary_early","summary_guard",
                     "summary_definite","summary_reset","summary_nested","summary_scoped"):
            branch_diff=call("dm_get_procedure_summary",path="/",name=proc)
            diff=branch_diff["summary"]["cfgDifferential"]
            assert diff["status"]=="equivalent",diff
            assert diff["subset"]=="structured_scalar_v1",diff
            assert diff["cfg"]["returnMask"]==diff["ast"]["returnMask"],diff
            assert diff["cfg"]["returnControlMask"]==diff["ast"]["returnControlMask"],diff
        for proc,indices in (("summary_loop",[0]),("summary_loop_chain",[0,1]),("summary_loop_guard",[0,1,2]),
                             ("summary_loop_return",[0,1,2,3]),("summary_loop_overwrite",[2]),("summary_loop_call",[0,1]),
                             ("summary_loop_jump",[0,1]),("summary_break_value",[0,1,2]),("summary_continue_value",[0,1,2]),
                             ("summary_jump_overwrite",[2]),("summary_do_once",[1]),("summary_do_return",[0]),
                             ("summary_do_break",[1]),("summary_nested_jump",[0,1,2,3])):
            loop=call("dm_get_procedure_summary",path="/",name=proc)
            assert loop["summary"]["status"]=="analyzed" and loop["summary"]["returnParameterIndices"]==indices,loop
            assert loop["loopIterations"]>=1 and not loop["complete"],loop
            if proc=="summary_loop_chain":
                assert loop["loopIterations"]>=4 and not loop["limitsReached"],loop
        for proc,indices in (("summary_recursive",[]),("summary_rec_swap",[0,1,2]),("summary_mutual_a",[0,1,2]),
                             ("summary_mutual_b",[0,1,2]),("summary_rec_caller",[0,1,2])):
            recursive=call("dm_get_procedure_summary",path="/",name=proc,limit=100)
            assert recursive["summary"]["status"]=="analyzed" and recursive["summary"]["returnParameterIndices"]==indices,recursive
            assert not recursive["terminationProven"] and not recursive["complete"] and recursive["recursionRounds"]>=1,recursive
            groups=recursive["recursiveComponents"]
            assert len(groups)==1,recursive
            expected={"summary_mutual_a","summary_mutual_b"} if proc.startswith("summary_mutual") or proc=="summary_rec_caller" else {proc}
            assert {member["name"] for member in groups[0]}==expected,recursive
            assert recursive["summary"]["recursiveComponent"]==(None if proc=="summary_rec_caller" else 0),recursive
            if proc=="summary_rec_swap":
                assert recursive["recursionRounds"]>=2 and not recursive["limitsReached"],recursive
        for proc in ("summary_rec_bad_a","summary_rec_bad_b","summary_rec_bad_caller"):
            unsupported=call("dm_get_procedure_summary",path="/",name=proc)
            assert unsupported["summary"]["status"]=="unsupported" and unsupported["summary"]["returnParameterIndices"] is None,unsupported
        for proc,indices in (("summary_switch_select",[0,1,2]),("summary_switch_missing",[0,1]),
                             ("summary_switch_early",[0,1,2]),("summary_switch_loop",[0,1,2]),
                             ("summary_switch_continue",[0,1,2]),("summary_switch_contains_loop",[0,1])):
            switch_summary=call("dm_get_procedure_summary",path="/",name=proc)
            assert switch_summary["summary"]["status"]=="analyzed" and switch_summary["summary"]["returnParameterIndices"]==indices,switch_summary
            assert not switch_summary["complete"],switch_summary
        switch_unsupported=call("dm_get_procedure_summary",path="/",name="summary_switch_unsupported")
        assert switch_unsupported["summary"]["status"]=="unsupported" and switch_unsupported["summary"]["reason"]=="unsupported_statement",switch_unsupported
        for proc,indices in (("summary_for_classic",[0,1,2]),("summary_for_infinite",[1]),
                             ("summary_for_iter",[0,1]),("summary_for_iter_outer",[0,1]),
                             ("summary_for_key_value",[0,1]),("summary_for_range",[0,1,2,3]),
                             ("summary_for_early_return",[0,1,2]),("summary_for_continue",[0,1,2]),
                             ("summary_for_compound",[0,1])):
            for_summary=call("dm_get_procedure_summary",path="/",name=proc)
            assert for_summary["summary"]["status"]=="analyzed" and for_summary["summary"]["returnParameterIndices"]==indices,for_summary
            assert not for_summary["complete"],for_summary
        for_unsupported=call("dm_get_procedure_summary",path="/",name="summary_for_unsupported")
        assert for_unsupported["summary"]["status"]=="unsupported" and for_unsupported["summary"]["reason"]=="external_or_unknown_read",for_unsupported
        # CFG support does not turn structured summaries into an arbitrary
        # jump solver. Keep return dependency masks unavailable for labels.
        for proc_name,reason in (("cfg_label_block","labeled_control_flow"),("cfg_label_nested","labeled_control_flow"),
                                 ("cfg_goto_forward","goto"),("cfg_goto_backward","labeled_control_flow"),
                                 ("cfg_goto_block","goto")):
            label_summary=call("dm_get_procedure_summary",path="/",name=proc_name)
            assert label_summary["summary"]["status"]=="unsupported" and label_summary["summary"]["returnParameterIndices"] is None,label_summary
            assert label_summary["summary"]["reason"]==reason,label_summary
        for proc,indices in (("summary_try_throw",[0]),("summary_try_typed",[0]),("summary_try_join",[0,1]),
                             ("summary_try_shadow",[2]),("summary_try_shadow_break",[2]),
                             ("summary_try_rethrow",[0,1,2]),("summary_try_rethrow_value",[0]),
                             ("summary_try_crash",[0,1]),("summary_try_no_throw",[1]),
                             ("summary_try_no_throw_catch_read",[1]),("summary_try_loop",[0,1,2])):
            try_summary=call("dm_get_procedure_summary",path="/",name=proc)
            assert try_summary["summary"]["status"]=="analyzed" and try_summary["summary"]["returnParameterIndices"]==indices,try_summary
            assert not try_summary["complete"],try_summary
        for proc,reason in (("summary_try_unsupported","multiple_catch_parameters"),
                            ("summary_try_bad_read","external_or_unknown_read"),
                            ("summary_try_bad_throw","external_or_unknown_read")):
            try_rejected=call("dm_get_procedure_summary",path="/",name=proc)
            assert try_rejected["summary"]["status"]=="unsupported" and try_rejected["summary"]["reason"]==reason,try_rejected
        uncaught_throw=call("dm_get_procedure_summary",path="/",name="summary_throw_uncaught")
        assert uncaught_throw["summary"]["status"]=="analyzed" and uncaught_throw["summary"]["returnParameterIndices"]==[],uncaught_throw
        assert uncaught_throw["summary"]["throwParameterIndices"]==[0],uncaught_throw
        uncaught_channels=uncaught_throw["summary"]["completionChannels"]
        assert uncaught_channels["normalReturn"]=={"status":"not_observed","parameterIndices":[]},uncaught_channels
        assert uncaught_channels["explicitThrow"]=={"status":"observed","parameterIndices":[0],"selectionParameterIndices":[]},uncaught_channels
        assert uncaught_channels["crash"]["status"]=="not_observed" and uncaught_channels["unknownExceptional"]["status"]=="unmodeled",uncaught_channels
        crash_only=call("dm_get_procedure_summary",path="/",name="summary_crash_only")
        assert crash_only["summary"]["status"]=="analyzed" and crash_only["summary"]["returnParameterIndices"]==[],crash_only
        assert crash_only["summary"]["throwParameterIndices"]==[],crash_only
        crash_channels=crash_only["summary"]["completionChannels"]
        assert crash_channels["normalReturn"]["status"]=="not_observed" and crash_channels["explicitThrow"]["status"]=="not_observed",crash_channels
        assert crash_channels["crash"]["status"]=="observed" and crash_channels["unknownExceptional"]["status"]=="unmodeled",crash_channels
        # Interprocedural exception channels through exactly resolved global
        # calls: thrown-value dependencies bind catch parameters, rethrows and
        # nested calls propagate, recursion converges, CRASH is not catchable,
        # and unsupported dynamic dispatch remains explicitly unknown.
        inter_throw=call("dm_get_procedure_summary",path="/",name="inter_throw_value")
        assert inter_throw["summary"]["throwParameterIndices"]==[0],inter_throw
        assert inter_throw["summary"]["completionChannels"]["normalReturn"]["status"]=="not_observed",inter_throw
        inter_catch=call("dm_get_procedure_summary",path="/",name="inter_catch_value")
        assert inter_catch["summary"]["status"]=="analyzed" and inter_catch["summary"]["returnParameterIndices"]==[0],inter_catch
        assert inter_catch["summary"]["throwParameterIndices"]==[],inter_catch
        assert inter_catch["summary"]["completionChannels"]["explicitThrow"]["status"]=="not_observed",inter_catch
        inter_constant=call("dm_get_procedure_summary",path="/",name="inter_catch_constant")
        assert inter_constant["summary"]["returnParameterIndices"]==[] and inter_constant["summary"]["throwParameterIndices"]==[],inter_constant
        inter_constant_callee=call("dm_get_procedure_summary",path="/",name="inter_throw_constant")
        assert inter_constant_callee["summary"]["completionChannels"]["explicitThrow"]=={"status":"observed","parameterIndices":[],"selectionParameterIndices":[]},inter_constant_callee
        inter_maybe=call("dm_get_procedure_summary",path="/",name="inter_maybe_throw")
        assert inter_maybe["summary"]["returnParameterIndices"]==[0] and inter_maybe["summary"]["throwParameterIndices"]==[1],inter_maybe
        assert inter_maybe["summary"]["completionChannels"]["normalReturn"]["status"]=="observed",inter_maybe
        assert inter_maybe["summary"]["completionChannels"]["explicitThrow"]["status"]=="observed",inter_maybe
        inter_catch_maybe=call("dm_get_procedure_summary",path="/",name="inter_catch_maybe")
        assert inter_catch_maybe["summary"]["status"]=="analyzed" and inter_catch_maybe["summary"]["returnParameterIndices"]==[0,1],inter_catch_maybe
        assert inter_catch_maybe["summary"]["throwParameterIndices"]==[] and inter_catch_maybe["summary"]["completionChannels"]["explicitThrow"]["status"]=="not_observed",inter_catch_maybe
        inter_propagate=call("dm_get_procedure_summary",path="/",name="inter_propagate")
        assert inter_propagate["summary"]["returnParameterIndices"]==[0,2] and inter_propagate["summary"]["throwParameterIndices"]==[1],inter_propagate
        inter_outer=call("dm_get_procedure_summary",path="/",name="inter_outer",limit=100)
        assert inter_outer["summary"]["returnParameterIndices"]==[] and inter_outer["summary"]["throwParameterIndices"]==[0],inter_outer
        assert inter_outer["summary"]["completionChannels"]["normalReturn"]["status"]=="not_observed",inter_outer
        inter_outer_names={v["procedure"]["name"] for v in inter_outer["summaries"]["items"]}
        assert {"inter_outer","inter_inner","inter_throw_value"}<=inter_outer_names,inter_outer
        inter_nested=call("dm_get_procedure_summary",path="/",name="inter_nested_rethrow")
        assert inter_nested["summary"]["returnParameterIndices"]==[0,2] and inter_nested["summary"]["throwParameterIndices"]==[],inter_nested
        assert inter_nested["summary"]["completionChannels"]["normalReturn"]["status"]=="observed",inter_nested
        inter_mutual=call("dm_get_procedure_summary",path="/",name="inter_mutual_a",limit=100)
        assert inter_mutual["summary"]["returnParameterIndices"]==[] and inter_mutual["summary"]["throwParameterIndices"]==[1],inter_mutual
        assert inter_mutual["summary"]["completionChannels"]["normalReturn"]["status"]=="not_observed",inter_mutual
        assert inter_mutual["recursionRounds"]>=1 and len(inter_mutual["recursiveComponents"])==1,inter_mutual
        assert {v["name"] for v in inter_mutual["recursiveComponents"][0]}=={"inter_mutual_a","inter_mutual_b"},inter_mutual
        inter_crash=call("dm_get_procedure_summary",path="/",name="inter_crash_caller",limit=100)
        assert inter_crash["summary"]["returnParameterIndices"]==[] and inter_crash["summary"]["throwParameterIndices"]==[],inter_crash
        crash_caller_channels=inter_crash["summary"]["completionChannels"]
        assert crash_caller_channels["normalReturn"]["status"]=="not_observed" and crash_caller_channels["explicitThrow"]["status"]=="not_observed",crash_caller_channels
        assert crash_caller_channels["crash"]["status"]=="observed",crash_caller_channels
        inter_dynamic=call("dm_get_procedure_summary",path="/",name="inter_dynamic_caller")
        assert inter_dynamic["summary"]["status"]=="unsupported" and inter_dynamic["summary"]["returnParameterIndices"] is None,inter_dynamic
        assert inter_dynamic["summary"]["throwParameterIndices"] is None,inter_dynamic
        dynamic_channels=inter_dynamic["summary"]["completionChannels"]
        assert dynamic_channels["normalReturn"]["status"]=="unsupported" and dynamic_channels["explicitThrow"]["status"]=="unsupported",dynamic_channels
        assert dynamic_channels["explicitThrow"]=={"status":"unsupported","parameterIndices":None,"selectionParameterIndices":None},dynamic_channels
        assert dynamic_channels["crash"]["status"]=="unsupported" and dynamic_channels["unknownExceptional"]["status"]=="unmodeled",dynamic_channels
        fix_callee=call("dm_get_procedure_summary",path="/",name="fix_callee_throw")
        assert fix_callee["summary"]["returnParameterIndices"]==[0] and fix_callee["summary"]["throwParameterIndices"]==[1],fix_callee
        assert fix_callee["summary"]["completionChannels"]["explicitThrow"]["selectionParameterIndices"]==[0],fix_callee
        fix_catch=call("dm_get_procedure_summary",path="/",name="fix_catch_callee")
        assert fix_catch["summary"]["returnParameterIndices"]==[0] and fix_catch["summary"]["throwParameterIndices"]==[],fix_catch
        fix_rethrow=call("dm_get_procedure_summary",path="/",name="fix_rethrow_callee")
        assert fix_rethrow["summary"]["returnParameterIndices"]==[0,2] and fix_rethrow["summary"]["throwParameterIndices"]==[1],fix_rethrow
        fix_iter_throw=call("dm_get_procedure_summary",path="/",name="fix_iter_throw")
        assert fix_iter_throw["summary"]["status"]=="analyzed" and fix_iter_throw["summary"]["returnParameterIndices"]==[],fix_iter_throw
        assert fix_iter_throw["summary"]["throwParameterIndices"]==[0] and fix_iter_throw["summary"]["completionChannels"]["normalReturn"]["status"]=="not_observed",fix_iter_throw
        fix_iter_crash=call("dm_get_procedure_summary",path="/",name="fix_iter_crash")
        assert fix_iter_crash["summary"]["status"]=="analyzed" and fix_iter_crash["summary"]["returnParameterIndices"]==[],fix_iter_crash
        assert fix_iter_crash["summary"]["throwParameterIndices"]==[] and fix_iter_crash["summary"]["completionChannels"]["normalReturn"]["status"]=="not_observed",fix_iter_crash
        assert fix_iter_crash["summary"]["completionChannels"]["crash"]["status"]=="observed",fix_iter_crash
        fix_ternary=call("dm_get_procedure_summary",path="/",name="fix_ternary")
        assert fix_ternary["summary"]["returnParameterIndices"]==[0,1,2],fix_ternary
        assert fix_ternary["summary"]["cfgDifferential"]["status"]=="equivalent",fix_ternary
        assert fix_ternary["summary"]["cfgDifferential"]["cfg"]["returnMask"]==7,fix_ternary
        fix_ternary_throw=call("dm_get_procedure_summary",path="/",name="fix_ternary_throw")
        assert fix_ternary_throw["summary"]["returnParameterIndices"]==[0,1] and fix_ternary_throw["summary"]["throwParameterIndices"]==[],fix_ternary_throw
        fix_rec=call("dm_get_procedure_summary",path="/",name="fix_rec_a",limit=100)
        assert fix_rec["summary"]["status"]=="analyzed" and fix_rec["recursionRounds"]>=1,fix_rec
        assert fix_rec["summary"]["returnParameterIndices"]==[0,1] and fix_rec["summary"]["throwParameterIndices"]==[1],fix_rec
        assert {v["procedure"]["name"] for v in fix_rec["summaries"]["items"]}=={"fix_rec_a","fix_throw_after"},fix_rec
        fix_do=call("dm_get_procedure_summary",path="/",name="fix_do_crash")
        assert fix_do["summary"]["returnParameterIndices"]==[0] and fix_do["summary"]["completionChannels"]["crash"]["status"]=="observed",fix_do
        fix_for=call("dm_get_procedure_summary",path="/",name="fix_for_crash")
        assert fix_for["summary"]["returnParameterIndices"]==[0] and fix_for["summary"]["completionChannels"]["crash"]["status"]=="observed",fix_for
        fix_switch=call("dm_get_procedure_summary",path="/",name="fix_switch_case")
        assert fix_switch["summary"]["status"]=="analyzed" and fix_switch["summary"]["returnParameterIndices"]==[],fix_switch
        assert fix_switch["summary"]["throwParameterIndices"]==[0] and fix_switch["summary"]["completionChannels"]["normalReturn"]["status"]=="not_observed",fix_switch
        review_ok=call("dm_get_procedure_summary",path="/",name="review_ir_params16")
        assert review_ok["summary"]["status"]=="analyzed" and review_ok["summary"]["returnParameterIndices"]==[15],review_ok
        assert review_ok["summary"]["cfgDifferential"]["status"]=="equivalent",review_ok
        for proc in ("review_linear_bool","review_linear_or"):
            linear_bool=call("dm_get_procedure_summary",path="/",name=proc)
            assert linear_bool["summary"]["returnParameterIndices"]==[0,1],linear_bool
            assert linear_bool["summary"]["cfgDifferential"]["status"]=="equivalent",linear_bool
        for proc,reason in (("review_ir_params17","parameter_capacity"),("review_ir_varargs","varargs"),
                            ("review_ir_local_capacity","local_capacity"),("review_ir_statements","statement_capacity")):
            rejected=call("dm_get_procedure_summary",path="/",name=proc)
            diff=rejected["summary"]["cfgDifferential"]
            assert rejected["summary"]["status"]=="unsupported" and rejected["summary"]["returnParameterIndices"] is None,rejected
            assert diff["status"]=="unsupported_subset" and diff["reason"]==reason,diff
            assert "cfg" not in diff,diff
        deep=call("dm_get_procedure_summary",path="/",name="review_ir_expr_depth")
        deep_diff=deep["summary"]["cfgDifferential"]
        assert deep["summary"]["status"]=="unsupported" and deep_diff["status"]=="unsupported_subset" and "cfg" not in deep_diff,deep
        assert deep["summary"]["reason"]=="expression_budget" and deep_diff["astReason"]=="expression_budget",deep
        sc_crash=call("dm_get_procedure_summary",path="/",name="review_sc_crash")
        assert sc_crash["summary"]["returnParameterIndices"]==[0] and sc_crash["summary"]["completionChannels"]["crash"]["status"]=="observed",sc_crash
        sc_crash_or=call("dm_get_procedure_summary",path="/",name="review_sc_crash_or")
        assert sc_crash_or["summary"]["returnParameterIndices"]==[0] and sc_crash_or["summary"]["completionChannels"]["crash"]["status"]=="observed",sc_crash_or
        sc_normal=call("dm_get_procedure_summary",path="/",name="review_sc_normal")
        assert sc_normal["summary"]["status"]=="analyzed" and sc_normal["summary"]["returnParameterIndices"]==[],sc_normal
        sc_throw_bare=call("dm_get_procedure_summary",path="/",name="review_sc_throw_bare")
        assert sc_throw_bare["summary"]["returnParameterIndices"]==[0],sc_throw_bare
        assert sc_throw_bare["summary"]["throwParameterIndices"]==[1],sc_throw_bare
        assert sc_throw_bare["summary"]["completionChannels"]["explicitThrow"]["selectionParameterIndices"]==[0],sc_throw_bare
        sc_throw_caught=call("dm_get_procedure_summary",path="/",name="review_sc_throw_caught")
        assert sc_throw_caught["summary"]["returnParameterIndices"]==[0] and sc_throw_caught["summary"]["throwParameterIndices"]==[],sc_throw_caught
        order_args=call("dm_get_procedure_summary",path="/",name="review_order_args")
        assert order_args["summary"]["returnParameterIndices"]==[0] and order_args["summary"]["completionChannels"]["crash"]["status"]=="observed",order_args
        order_call=call("dm_get_procedure_summary",path="/",name="review_order_call")
        assert order_call["summary"]["returnParameterIndices"]==[0] and order_call["summary"]["throwParameterIndices"]==[],order_call
        throw_ternary=call("dm_get_procedure_summary",path="/",name="review_throw_ternary")
        assert throw_ternary["summary"]["returnParameterIndices"]==[0] and throw_ternary["summary"]["throwParameterIndices"]==[],throw_ternary
        assert throw_ternary["summary"]["completionChannels"]["crash"]["status"]=="observed",throw_ternary
        if_condition_crash=call("dm_get_procedure_summary",path="/",name="review_if_condition_crash")
        assert if_condition_crash["summary"]["returnParameterIndices"]==[0] and if_condition_crash["summary"]["completionChannels"]["crash"]["status"]=="observed",if_condition_crash
        switch_condition_crash=call("dm_get_procedure_summary",path="/",name="review_switch_condition_crash")
        assert switch_condition_crash["summary"]["returnParameterIndices"]==[0],switch_condition_crash
        switch_abort=call("dm_get_procedure_summary",path="/",name="review_switch_abort")
        assert switch_abort["summary"]["returnParameterIndices"]==[0] and switch_abort["summary"]["throwParameterIndices"]==[1],switch_abort
        assert switch_abort["summary"]["completionChannels"]["explicitThrow"]["selectionParameterIndices"]==[0],switch_abort
        for_break_selector=call("dm_get_procedure_summary",path="/",name="review_for_break_selector")
        assert for_break_selector["summary"]["status"]=="analyzed" and for_break_selector["summary"]["returnParameterIndices"]==[0],for_break_selector
        do_condition_crash=call("dm_get_procedure_summary",path="/",name="review_do_condition_crash")
        assert do_condition_crash["summary"]["returnParameterIndices"]==[0,1] and do_condition_crash["summary"]["completionChannels"]["crash"]["status"]=="observed",do_condition_crash
        call_unconditional=call("dm_get_procedure_summary",path="/",name="review_call_unconditional")
        assert call_unconditional["summary"]["status"]=="analyzed" and call_unconditional["summary"]["returnParameterIndices"]==[],call_unconditional
        assert call_unconditional["summary"]["completionChannels"]["normalReturn"]["status"]=="observed",call_unconditional
        spawn_callees=call("dm_get_callees",path="/",name="spawn_inventory_probe",limit=100)
        spawn_callee_rows=spawn_callees["calls"]["items"]
        delay_row=next(v for v in spawn_callee_rows if v["name"]=="spawn_delay_inventory_target")
        async_row=next(v for v in spawn_callee_rows if v["name"]=="spawn_async_inventory_target")
        assert delay_row["async"] is False,delay_row
        assert async_row["async"] is True,async_row
        spawn_flow=call("dm_get_data_flow",path="/",name="spawn_inventory_probe",limit=100)
        spawn_events=spawn_flow["events"]["items"]
        assert any(e["async"] and e["kind"]=="assignment" and e["opaque"] for e in spawn_events),spawn_events
        assert any(not e["async"] and e["kind"]=="assignment" and not e["opaque"] for e in spawn_events),spawn_events
        assert any(e["async"] and e["kind"]=="return" for e in spawn_events),spawn_events
        spawn_cfg=call("dm_get_control_flow",path="/",name="spawn_inventory_probe",limit=100)
        assert spawn_cfg["schedulingModeled"] is False and not spawn_cfg["allStatementKindsModeled"],spawn_cfg
        assert "spawn" in spawn_cfg["unsupportedConstructs"],spawn_cfg
        spawn_node=next(n for n in spawn_cfg["nodes"]["items"] if n["kind"]=="spawn")
        assert spawn_node["asyncBoundary"] is True,spawn_node
        assert {e["kind"] for e in spawn_node["successors"]}=={"unmodeled","possible_next"},spawn_node
        spawn_summary=call("dm_get_procedure_summary",path="/",name="spawn_inventory_probe")
        assert spawn_summary["summary"]["status"]=="unsupported" and spawn_summary["summary"]["reason"]=="async_spawn",spawn_summary
        assert spawn_summary["summary"]["returnParameterIndices"] is None and spawn_summary["summary"]["throwParameterIndices"] is None,spawn_summary
        assert spawn_summary["summary"]["completionChannels"]["normalReturn"]["status"]=="unsupported",spawn_summary
        assert spawn_summary["summary"]["cfgDifferential"]["status"]=="unsupported_subset",spawn_summary
        assert spawn_summary["summary"]["cfgDifferential"]["reason"]=="unsupported_construct",spawn_summary
        nonlinear_subset=call("dm_get_procedure_summary",path="/",name="fix_callee_throw")
        assert nonlinear_subset["summary"]["cfgDifferential"]["status"]=="unsupported_subset",nonlinear_subset
        assert nonlinear_subset["summary"]["cfgDifferential"]["reason"]=="unsupported_statement",nonlinear_subset
        for proc,reason in (("summary_omitted","nonexact_argument_arity"),("summary_named","unsupported_expression"),
                            ("summary_missing","no_explicit_final_return"),("summary_shadow","ambiguous_local")):
            rejected=call("dm_get_procedure_summary",path="/",name=proc)
            assert rejected["summary"]["status"]=="unsupported" and rejected["summary"]["reason"]==reason,rejected
        missing_cfg=call("dm_get_procedure_summary",path="/",name="summary_missing")
        assert missing_cfg["summary"]["cfgDifferential"]["status"]=="unsupported_subset",missing_cfg
        assert missing_cfg["summary"]["cfgDifferential"]["reason"]=="no_explicit_final_return",missing_cfg
        shadow_cfg=call("dm_get_procedure_summary",path="/",name="summary_shadow")
        assert shadow_cfg["summary"]["cfgDifferential"]["status"]=="unsupported_subset",shadow_cfg
        assert shadow_cfg["summary"]["cfgDifferential"]["reason"]=="ambiguous_local",shadow_cfg
        assert shadow_cfg["summary"]["cfgDifferential"]["astReason"]=="ambiguous_local",shadow_cfg
        # Native rename uses the same semantic worker and never writes files.
        before_rename=(root/"probe.dm").read_bytes(),(root/"other.dm").read_bytes()
        rename=call("dm_prepare_rename",file="probe.dm",line=5,column=17,newName="probe_value_new",referenceFiles=["other.dm"])
        assert rename["backend"]=="native" and rename["resolved"] and not rename["safeToApply"] and not rename["writesPerformed"],rename
        assert rename["nativeCoverage"]["referenceTotal"]==2,rename
        assert rename["scopeConflicts"]["status"]=="no_member_conflicts_observed" and not rename["scopeConflicts"]["complete"],rename
        inherited_conflict=call("dm_prepare_rename",file="probe.dm",line=5,column=17,newName="child_a_value",referenceFiles=["other.dm"])
        scope=inherited_conflict["scopeConflicts"]
        assert scope["status"]=="review_required" and scope["blockingConflicts"]==0,scope
        assert any(row["relation"]=="descendant" and row["owner"]=="/datum/probe/child_a" and row["name"]=="child_a_value" for row in scope["items"]),scope
        source_lines=(root/"probe.dm").read_text(encoding="utf-8").splitlines()
        proc_line=next(i for i,v in enumerate(source_lines,1) if "return src.probe_run()" in v)
        proc_col=source_lines[proc_line-1].index("probe_run")+2
        proc_conflict=call("dm_prepare_rename",file="probe.dm",line=proc_line,column=proc_col,newName="invoke_probe")
        scope=proc_conflict["scopeConflicts"]
        assert scope["status"]=="blocking_conflict" and scope["blockingConflicts"]==1,scope
        assert any(row["relation"]=="same_owner" and row["name"]=="invoke_probe" and row["blocking"] for row in scope["items"]),scope
        assert any(row["relation"]=="descendant" and row["reason"]=="old_procedure_family" for row in scope["items"]),scope
        blocked=call("dm_prepare_rename_patch",file="probe.dm",line=proc_line,column=proc_col,newName="invoke_probe")["plan"]
        assert blocked["scopeConflicts"]["blockingConflicts"]==1,blocked
        blocked_ids=[e["id"] for e in blocked["edits"] if e["file"]=="probe.dm"]
        assert blocked_ids,blocked
        blocked_dry=call("dm_validate_rename_patch",planId=blocked["id"],editIds=blocked_ids,semanticCheck=False)
        assert blocked_dry["status"]=="text_preconditions_verified" and blocked_dry["semanticWriteBlocked"],blocked_dry
        assert blocked_dry["scopeConflicts"]["blockingConflicts"]==1,blocked_dry
        blocked_apply=call("dm_apply_rename_patch",planId=blocked["id"],editIds=blocked_ids,expectedAfterSha256=blocked_dry["files"][0]["afterSha256"],acknowledgePartialRename=True,semanticValidationId="")
        assert blocked_apply["status"]=="precondition_failed" and blocked_apply["detail"]=="same_owner_member_conflict" and not blocked_apply["writesPerformed"],blocked_apply
        # Same spelling in a different procedure is not a parameter conflict.
        parameter_source=(root/"other.dm").read_text(encoding="utf-8").splitlines()
        add_header=next(i for i,v in enumerate(parameter_source,1) if v.startswith("/proc/boundary_add("))
        arg_line=add_header+1
        arg_col=parameter_source[arg_line-1].index("a+b")+1
        parameter_collision=call("dm_prepare_rename",file="other.dm",line=arg_line,column=arg_col,newName="b")
        assert parameter_collision["resolved"],parameter_collision
        scope=parameter_collision["scopeConflicts"]
        assert scope["status"]=="blocking_conflict" and scope["kind"]=="parameter" and scope["blockingConflicts"]==1,scope
        assert scope["parameterListChecked"] and not scope["lexicalScopesChecked"] and not scope["complete"],scope
        assert scope["items"][0]["procedure"]=="boundary_add" and scope["items"][0]["name"]=="b",scope
        labels=scope["namedArgumentEvidence"]
        assert labels["status"]=="review_required" and not labels["complete"],labels
        assert any(row["label"]["name"]=="a" and row["reason"]=="old_parameter_label" and row["call"]["source"]["name"]=="boundary_named" for row in labels["items"]),labels
        assert any(row["label"]["name"]=="b" and row["reason"]=="proposed_parameter_label" for row in labels["items"]),labels
        free=call("dm_prepare_rename",file="other.dm",line=arg_line,column=arg_col,newName="x")
        assert free["scopeConflicts"]["status"]=="no_parameter_conflicts_observed",free
        parameter_plan=call("dm_prepare_rename_patch",file="other.dm",line=arg_line,column=arg_col,newName="b")["plan"]
        parameter_ids=[e["id"] for e in parameter_plan["edits"]]
        parameter_dry=call("dm_validate_rename_patch",planId=parameter_plan["id"],editIds=parameter_ids,semanticCheck=False)
        assert parameter_dry["status"]=="text_preconditions_verified" and parameter_dry["semanticWriteBlocked"],parameter_dry
        assert parameter_dry["scopeConflicts"]["blockingConflicts"]==1,parameter_dry
        parameter_apply=call("dm_apply_rename_patch",planId=parameter_plan["id"],editIds=parameter_ids,
            expectedAfterSha256=parameter_dry["files"][0]["afterSha256"],acknowledgePartialRename=True,semanticValidationId="")
        assert parameter_apply["status"]=="precondition_failed" and parameter_apply["detail"]=="same_procedure_parameter_conflict" and not parameter_apply["writesPerformed"],parameter_apply
        local_line=next(i for i,v in enumerate(source_lines,1) if "local_value += amount" in v)
        local_col=source_lines[local_line-1].index("local_value")+2
        local_parameter=call("dm_prepare_rename",file="probe.dm",line=local_line,column=local_col,newName="amount")
        scope=local_parameter["scopeConflicts"]
        assert scope["status"]=="review_required" and scope["kind"]=="local" and scope["blockingConflicts"]==0,scope
        assert scope["parameterListChecked"] and not scope["complete"],scope
        assert any(row["reason"]=="potential_parameter_shadowing" and row["name"]=="amount" and not row["blocking"] for row in scope["items"]),scope
        overlap=chain_at("rename_inner += rename_outer","rename_inner","dm_prepare_rename",newName="rename_outer")
        scope=overlap["scopeConflicts"]
        assert scope["status"]=="review_required" and scope["blockingConflicts"]==0,scope
        assert any(row["reason"]=="overlapping_local_scope" and row["name"]=="rename_outer" and row["procedure"]=="local_rename_probe" for row in scope["items"]),scope
        capture=local_parameter["scopeConflicts"]["captureEvidence"]
        assert capture["status"]=="review_required" and not capture["complete"],capture
        assert any(row["reason"]=="existing_reference_may_be_captured" and row["currentSymbol"]["kind"]=="parameter"
            and row["currentSymbol"]["name"]=="amount" and not row["blocking"] for row in capture["items"]),capture
        outer_capture=chain_at("rename_inner += rename_outer","rename_outer","dm_prepare_rename",newName="rename_inner")
        capture=outer_capture["scopeConflicts"]["captureEvidence"]
        assert any(row["reason"]=="renamed_reference_may_bind_to_local" and row["competingSymbol"]["name"]=="rename_inner"
            for row in capture["items"]),capture
        parameter_capture=call("dm_prepare_rename",file="probe.dm",line=local_line,column=source_lines[local_line-1].index("amount")+2,newName="local_value")
        capture=parameter_capture["scopeConflicts"]["captureEvidence"]
        assert any(row["reason"]=="renamed_reference_may_bind_to_local" and row["competingSymbol"]["name"]=="local_value"
            for row in capture["items"]),capture
        unrelated=chain_at("rename_inner += rename_outer","rename_inner","dm_prepare_rename",newName="rename_unrelated")
        assert unrelated["scopeConflicts"]["status"]=="no_local_conflicts_observed" and unrelated["scopeConflicts"]["total"]==0,unrelated
        assert unrelated["scopeConflicts"]["captureEvidence"]["total"]==0,unrelated
        exact=[v for v in rename["locations"]["items"] if v["status"]=="exact_token_candidate"]
        assert any(v["file"]=="probe.dm" and v["line"]==5 for v in exact),rename
        assert any(v["file"]=="other.dm" and v["line"]==2 for v in exact),rename
        assert all(v["replacement"]["expectedText"]=="probe_value" and len(v["sha256"])==64 for v in exact),rename
        first_rename=call("dm_prepare_rename",file="probe.dm",line=5,column=17,newName="probe_value_new",referenceFiles=["other.dm"],limit=1,expectedRevision=rename["revision"])
        assert first_rename["locations"]["items"]==rename["locations"]["items"][:1],first_rename
        assert before_rename==((root/"probe.dm").read_bytes(),(root/"other.dm").read_bytes())
        patch=call("dm_prepare_rename_patch",file="probe.dm",line=5,column=17,newName="probe_value_new",
            referenceFiles=["other.dm"],expectedRevision=rename["revision"])
        assert patch["status"]=="review_required" and not patch["safeToApply"] and not patch["writesPerformed"],patch
        plan=patch["plan"]
        assert plan["symbolId"]==field_id and plan["revision"]==rename["revision"],plan
        assert len(plan["edits"])==len(exact),plan
        chosen=[e for e in plan["edits"] if e["file"]=="other.dm" and e["line"]==2]
        assert len(chosen)==1,chosen
        dry=call("dm_validate_rename_patch",planId=plan["id"],editIds=[chosen[0]["id"]],semanticCheck=False)
        assert dry["status"]=="text_preconditions_verified" and not dry["writesPerformed"] and not dry["safeToApply"],dry
        assert not dry["semanticWriteBlocked"] and dry["scopeConflicts"]["blockingConflicts"]==0 and not dry["scopeConflicts"]["complete"],dry
        assert dry["semantic"] is None,dry
        isolated=call("dm_validate_rename_patch",planId=plan["id"],editIds=[chosen[0]["id"]],semanticCheck=True)
        assert isolated["status"]=="text_preconditions_verified" and not isolated["writesPerformed"],isolated
        semantic=isolated["semantic"]
        assert not semantic["complete"] and not semantic["workspaceWritesPerformed"],semantic
        assert semantic["baseline"]["errors"]==0 and len(semantic["items"])==1,semantic
        assert semantic["items"][0]["beforeMatchesPlan"] and not semantic["items"][0]["afterMatchesNameAndKind"],semantic
        assert semantic["bindingMismatches"]==1 and semantic["status"]!="selected_bindings_consistent",semantic
        assert semantic["projectedTargetSymbolId"] and semantic["declarationMismatches"]==1,semantic
        assert semantic["items"][0]["afterMatchesProjectedDeclaration"] is False,semantic
        watches=semantic["watchedReferences"]
        assert watches["total"]>=1 and any(w["reason"]=="unselected_plan_location" and w["beforeMatchesExpected"] for w in watches["items"]),watches
        assert watches["mismatches"]>=1,watches
        validation=isolated["semanticValidation"]
        assert validation["id"] and not validation["eligible"],validation
        gate_args=dict(planId=plan["id"],editIds=[chosen[0]["id"]],
            expectedAfterSha256=dry["files"][0]["afterSha256"],acknowledgePartialRename=True)
        missing=call("dm_apply_rename_patch",**gate_args,semanticValidationId="")
        assert missing["status"]=="precondition_failed" and missing["detail"]=="semantic_validation_required" and not missing["writesPerformed"],missing
        refused=call("dm_apply_rename_patch",**gate_args,semanticValidationId=validation["id"])
        assert refused["status"]=="precondition_failed" and refused["detail"]=="semantic_validation_not_consistent" and not refused["writesPerformed"],refused
        wrong_receipt=call("dm_apply_rename_patch",**gate_args,semanticValidationId="wrong")
        assert wrong_receipt["status"]=="precondition_failed" and wrong_receipt["detail"]=="semantic_validation_missing_or_mismatched",wrong_receipt
        different_ids=[e["id"] for e in plan["edits"] if e["file"]=="probe.dm"]
        assert different_ids,plan
        refused=call("dm_apply_rename_patch",planId=plan["id"],editIds=different_ids,
            expectedAfterSha256="0"*64,acknowledgePartialRename=True,semanticValidationId=validation["id"])
        assert refused["detail"]=="semantic_validation_missing_or_mismatched" and not refused["writesPerformed"],refused
        assert before_rename==((root/"probe.dm").read_bytes(),(root/"other.dm").read_bytes())
        import hashlib
        data=before_rename[1]
        lines=data.splitlines(keepends=True)
        edit=chosen[0];row=lines[edit["line"]-1];start=edit["startColumn"]-1;end=edit["endColumnExclusive"]-1
        assert row[start:end]==b"probe_value"
        lines[edit["line"]-1]=row[:start]+b"probe_value_new"+row[end:]
        assert dry["files"][0]["afterSha256"]==hashlib.sha256(b"".join(lines)).hexdigest(),dry
        assert before_rename==((root/"probe.dm").read_bytes(),(root/"other.dm").read_bytes())
        assert call("dm_validate_rename_patch",planId="wrong",editIds=[chosen[0]["id"]])["status"]=="plan_missing_or_replaced"
        
        resident=call("dm_get_performance")
        assert resident["processes"]["semanticWorker"] is not None and resident["processes"]["languageServer"] is None,resident
        context=call("dm_get_type_context",path="/datum/probe")
        assert context["ancestry"][0]["path"]=="/datum/probe",context
        final=call("dm_index_status")
        assert final["residencyEvictions"]==0 and final["graphStarts"]==1 and final["workerPid"] is None,final
        # Export is a deterministic, independently paginated representation
        # of the live shard, not an import or permission to restore it.
        export=call("dm_export_reference_shard",file="other.dm",limit=1)
        assert export["status"]=="exported" and export["formatVersion"]==1 and not export["semanticReuseAllowed"],export
        assert export["cacheHit"] and export["uses"]["total"]>1 and export["candidateCounts"]["total"]>1,export
        revision=export["revision"]
        rows=list(export["uses"]["items"]);counts=list(export["candidateCounts"]["items"])
        u=export["uses"]["nextOffset"];c=export["candidateCounts"]["nextOffset"]
        while u is not None or c is not None:
            page=call("dm_export_reference_shard",file="other.dm",offset=u if u is not None else export["uses"]["total"],
                countsOffset=c if c is not None else export["candidateCounts"]["total"],limit=100,expectedRevision=revision)
            assert page["cacheHit"] and page["revision"]==revision,page
            assert not page["uses"]["oversizedItem"] and not page["candidateCounts"]["oversizedItem"],page
            rows.extend(page["uses"]["items"]);counts.extend(page["candidateCounts"]["items"])
            u=page["uses"]["nextOffset"];c=page["candidateCounts"]["nextOffset"]
        assert len(rows)==export["uses"]["total"] and len(counts)==export["candidateCounts"]["total"],export
        matching=[r for r in rows if r["symbolId"]==field_id and r["selectorMask"]&export["selectors"]["field"]]
        other_use=next(r for r in cross["items"] if Path(r["location"]["file"]).name=="other.dm")
        assert len(matching)==1 and matching[0]["start"]["line"]==other_use["location"]["line"],matching
        assert matching[0]["access"]==other_use["access"] and matching[0]["resolution"]==other_use["resolution"],matching
        assert all(r["unresolved"]<=r["examined"] for r in counts),counts
        stale_export=call("dm_export_reference_shard",file="other.dm",expectedRevision=revision+1)
        assert "error" in stale_export,stale_export
        # A change in the other file changes the inherited field identity
        # without touching the source file of the reference query.
        other_path=root/"other.dm"
        other_before=other_path.read_text(encoding="utf-8")
        other_path.write_text(other_before+"\n/datum/probe/child_b/parent_type = /datum/unrelated\n",encoding="utf-8")
        call("dm_refresh_index")
        after_edit=call("dm_find_references",file="probe.dm",line=5,column=17,referenceFiles=["other.dm"])
        assert after_edit["revision"]!=cross["revision"] and after_edit["semanticReferenceIndex"]["builds"]==2,after_edit
        assert after_edit["annotationFreeFiles"]==0 and after_edit["semanticReferenceIndex"]["hits"]==0,after_edit
        assert after_edit["symbol"]["symbolId"]==field["symbol"]["symbolId"]==field_id,after_edit
        assert after_edit["total"]==1 and after_edit["items"]==field["items"],(field,after_edit)
        assert call("dm_index_status")["graphStarts"]==2,after_edit
        stale_patch=call("dm_validate_rename_patch",planId=plan["id"],editIds=[chosen[0]["id"]])
        assert stale_patch["status"]=="stale" and not stale_patch["writesPerformed"],stale_patch
        changed_export=call("dm_export_reference_shard",file="other.dm",limit=100,expectedRevision=after_edit["revision"])
        assert changed_export["revision"]!=revision and changed_export["cacheHit"],changed_export
        # The changed inherited reference is no longer indexed under the old field ID.
        assert not any(r["symbolId"]==field_id and r["start"]["line"]==other_use["location"]["line"] for r in changed_export["uses"]["items"]),changed_export
        # Use a fresh plan at the new revision. A consistent declaration
        # and all known uses must pass the mandatory semantic gate.
        def strict_plan(token,new_name,**kwargs):
            lines=(root/"probe.dm").read_text(encoding="utf-8").splitlines()
            line=next(i for i,v in enumerate(lines,1) if "return "+token in v)
            return call("dm_prepare_rename_patch",file="probe.dm",line=line,
                column=lines[line-1].index(token)+2,newName=new_name,**kwargs)["plan"]
        apply_plan=strict_plan("strict_single_value","strict_single_renamed",expectedRevision=after_edit["revision"])
        selected=[e["id"] for e in apply_plan["edits"]]
        assert len(selected)==2 and all(e["file"]=="probe.dm" for e in apply_plan["edits"]),apply_plan
        assert any("definition" in e["roles"] and e["expectedText"]=="strict_single_value" for e in apply_plan["edits"]),apply_plan
        verified=call("dm_validate_rename_patch",planId=apply_plan["id"],editIds=selected)
        assert verified["status"]=="text_preconditions_verified" and verified["semanticValidationRequired"],verified
        assert verified["semanticValidation"]["eligible"],verified
        evidence=verified["sourceOriginEvidence"]
        assert evidence["failure"] is None and evidence["checkedRanges"]==len(selected) and evidence["requests"]==1,evidence
        assert evidence["observedOverlaps"]==0 and not evidence["preprocessorOriginVerified"],evidence
        args=dict(planId=apply_plan["id"],editIds=selected,expectedAfterSha256=verified["files"][0]["afterSha256"],
            acknowledgePartialRename=True,semanticValidationId=verified["semanticValidation"]["id"])
        # A fresh semantic check supersedes the first receipt.
        renewed=call("dm_validate_rename_patch",planId=apply_plan["id"],editIds=selected)
        assert renewed["semanticValidation"]["eligible"],renewed
        superseded=call("dm_apply_rename_patch",**args)
        assert superseded["detail"]=="semantic_validation_missing_or_mismatched" and not superseded["writesPerformed"],superseded
        args["semanticValidationId"]=renewed["semanticValidation"]["id"]
        wrong=call("dm_apply_rename_patch",**dict(args,expectedAfterSha256="0"*64))
        assert wrong["status"]=="precondition_failed" and not wrong["writesPerformed"],wrong
        original=(root/"probe.dm").read_bytes()
        applied=call("dm_apply_rename_patch",**args)
        assert applied["status"]=="applied" and applied["writesPerformed"] and not applied["safeToApply"],applied
        assert applied["semanticValidationUsed"] and applied["semanticValidationId"]==args["semanticValidationId"],applied
        assert hashlib.sha256((root/"probe.dm").read_bytes()).hexdigest()==args["expectedAfterSha256"],applied
        assert (root/"probe.dm").read_bytes()!=original
        assert call("dm_validate_rename_patch",planId=apply_plan["id"],editIds=selected)["status"]=="plan_missing_or_replaced"
        # The undo receipt must not overwrite subsequent edits. Refresh the
        # observed revision explicitly after each fixture write.
        receipt=applied["rollbackId"]
        assert applied["rollbackScope"]=="persistent_workspace_journal",applied
        state=call("dm_refactor_recovery_status")
        assert state["status"]=="applied_present" and state["rollbackId"]==receipt,state
        assert state["originalBytes"]==len(original),state
        # Restart the host; the receipt must survive loss of process memory.
        p.stdin.close();p.wait(timeout=10)
        p=subprocess.Popen([exe],stdin=subprocess.PIPE,stdout=subprocess.PIPE,text=True,encoding="utf-8",env=env)
        q=queue.Queue()
        threading.Thread(target=reader,args=(p,q),daemon=True).start()
        request("initialize",dict(protocolVersion="2025-03-26",capabilities={},clientInfo=dict(name="recovery",version="1")))
        p.stdin.write(json.dumps(dict(jsonrpc="2.0",method="notifications/initialized"))+"\n");p.stdin.flush()
        state=call("dm_refactor_recovery_status")
        assert state["status"]=="applied_present" and state["rollbackId"]==receipt,state
        applied_bytes=(root/"probe.dm").read_bytes()
        (root/"probe.dm").write_bytes(applied_bytes+b"\n// external change\n")
        import time
        time.sleep(.3)
        current=call("dm_index_status")["revision"]
        denied=call("dm_refactor_rollback",rollbackId=receipt,expectedRevision=current,acknowledgeRollback=True)
        assert denied["status"]=="precondition_failed" and not denied["writesPerformed"],denied
        assert (root/"probe.dm").read_bytes()==applied_bytes+b"\n// external change\n"
        (root/"probe.dm").write_bytes(applied_bytes)
        time.sleep(.3)
        current=call("dm_index_status")["revision"]
        rolled=call("dm_refactor_rollback",rollbackId=receipt,expectedRevision=current,acknowledgeRollback=True)
        assert rolled["status"]=="rolled_back" and rolled["writesPerformed"],rolled
        assert (root/"probe.dm").read_bytes()==original
        state=call("dm_refactor_recovery_status")
        assert state["status"]=="original_present" and state["rollbackId"]==receipt,state
        assert call("dm_refactor_recovery_discard",rollbackId="wrong",acknowledgeDiscard=True)["status"]=="rollback_missing_or_replaced"
        assert call("dm_refactor_recovery_discard",rollbackId=receipt,acknowledgeDiscard=True)["status"]=="discarded"
        assert call("dm_refactor_recovery_status")["status"]=="empty"
        assert call("dm_refactor_rollback",rollbackId=receipt,expectedRevision=rolled["currentRevision"],acknowledgeRollback=True)["status"]=="rollback_missing_or_replaced"
        # Restore the initial inheritance relationship so the reviewed plan
        # contains references in both files. Use a mixed state to exercise
        # recovery from interrupted file-by-file application.
        other_path.write_text(other_before,encoding="utf-8")
        time.sleep(.3)
        call("dm_refresh_index")
        multi=strict_plan("strict_multi_value","strict_multi_renamed",referenceFiles=["other.dm"])
        ids=[e["id"] for e in multi["edits"]]
        assert len(ids)==3,multi
        preview=call("dm_validate_rename_patch",planId=multi["id"],editIds=ids)
        assert preview["status"]=="text_preconditions_verified" and len(preview["files"])==2,preview
        assert preview["semanticValidation"]["eligible"],preview
        evidence=preview["sourceOriginEvidence"]
        assert evidence["failure"] is None and evidence["checkedRanges"]==len(ids) and evidence["requests"]==2,evidence
        assert evidence["observedOverlaps"]==0 and not evidence["preprocessorOriginVerified"],evidence
        validation_id=preview["semanticValidation"]["id"]
        hashes={f["file"]:f["afterSha256"] for f in preview["files"]}
        before={f:(root/f).read_bytes() for f in hashes}
        wrong=dict(hashes);wrong["other.dm"]="0"*64
        rejected=call("dm_apply_rename_transaction",planId=multi["id"],editIds=ids,expectedAfterHashes=wrong,acknowledgePartialRename=True,semanticValidationId=validation_id)
        assert rejected["status"]=="precondition_failed" and not rejected["writesPerformed"],rejected
        assert all((root/f).read_bytes()==v for f,v in before.items())
        transaction=call("dm_apply_rename_transaction",planId=multi["id"],editIds=ids,expectedAfterHashes=hashes,acknowledgePartialRename=True,semanticValidationId=validation_id)
        assert transaction["status"]=="applied" and transaction["replacedFiles"]==2,transaction
        assert transaction["semanticValidationUsed"] and transaction["semanticValidationId"]==validation_id,transaction
        assert all(hashlib.sha256((root/f).read_bytes()).hexdigest()==v for f,v in hashes.items())
        assert call("dm_refactor_recovery_status")["status"]=="applied_present"
        (root/"other.dm").write_bytes(before["other.dm"])
        time.sleep(.3)
        mixed=call("dm_refactor_recovery_status")
        assert mixed["status"]=="partially_applied" and {f["status"] for f in mixed["files"]}=={"original_present","applied_present"},mixed
        (root/"other.dm").write_bytes(before["other.dm"]+b"\n// conflict\n")
        time.sleep(.3)
        conflict=call("dm_refactor_recovery_status")
        assert conflict["status"]=="content_conflict",conflict
        rejected=call("dm_refactor_rollback",rollbackId=transaction["rollbackId"],expectedRevision=conflict["currentRevision"],acknowledgeRollback=True)
        assert rejected["status"]=="precondition_failed" and not rejected["writesPerformed"],rejected
        assert hashlib.sha256((root/"probe.dm").read_bytes()).hexdigest()==hashes["probe.dm"]
        (root/"other.dm").write_bytes(before["other.dm"])
        time.sleep(.3)
        mixed=call("dm_refactor_recovery_status")
        restored=call("dm_refactor_rollback",rollbackId=transaction["rollbackId"],expectedRevision=mixed["currentRevision"],acknowledgeRollback=True)
        assert restored["status"]=="rolled_back" and restored["restoredFiles"]==1,restored
        assert all((root/f).read_bytes()==v for f,v in before.items())
        assert call("dm_refactor_recovery_status")["status"]=="original_present"
        assert call("dm_refactor_recovery_discard",rollbackId=transaction["rollbackId"],acknowledgeDiscard=True)["status"]=="discarded"
        # Whole-signature application uses the same persistent recovery engine.
        signature_original=(root/"other.dm").read_bytes()
        prepared=call("dm_prepare_signature_patch",path="/",name="signature_text_target",newOrder=[1,0])
        assert prepared["status"]=="review_required" and not prepared["writesPerformed"],prepared
        first_signature_plan=prepared["plan"]
        evidence=prepared["sourceOriginEvidence"]
        assert evidence["failure"] is None and evidence["checkedRanges"]==len(first_signature_plan["edits"]) and evidence["requests"]==1,evidence
        assert evidence["observedOverlaps"]==0 and not evidence["complete"],evidence
        prepared=call("dm_prepare_signature_patch",path="/",name="signature_text_target",newOrder=[1,0])
        plan=prepared["plan"]
        hashes={f["file"]:f["afterSha256"] for f in plan["files"]}
        apply_args=dict(planId=plan["id"],semanticValidationId=plan["semanticValidationId"],expectedAfterHashes=hashes,acknowledgeCoverage=True)
        replaced=call("dm_apply_signature_patch",**dict(apply_args,planId=first_signature_plan["id"],semanticValidationId=first_signature_plan["semanticValidationId"]))
        assert replaced["status"]=="plan_missing_or_replaced" and not replaced["writesPerformed"],replaced
        denied=call("dm_apply_signature_patch",**dict(apply_args,semanticValidationId="wrong"))
        assert denied["detail"]=="semantic_validation_missing_or_mismatched" and not denied["writesPerformed"],denied
        denied=call("dm_apply_signature_patch",**dict(apply_args,expectedAfterHashes={f:"0"*64 for f in hashes}))
        assert denied["detail"]=="reviewed_after_hash_mismatch" and not denied["writesPerformed"],denied
        assert (root/"other.dm").read_bytes()==signature_original
        signature_applied=call("dm_apply_signature_patch",**apply_args)
        assert signature_applied["status"]=="applied" and signature_applied["semanticValidationUsed"],signature_applied
        assert all(hashlib.sha256((root/f).read_bytes()).hexdigest()==h for f,h in hashes.items())
        assert b"signature_text_target(b, a)" in (root/"other.dm").read_bytes()
        assert b"signature_text_target(20, 10)" in (root/"other.dm").read_bytes()
        assert call("dm_apply_signature_patch",**apply_args)["status"]=="plan_missing_or_replaced"
        state=call("dm_refactor_recovery_status")
        assert state["status"]=="applied_present" and state["rollbackId"]==signature_applied["rollbackId"],state
        rolled=call("dm_refactor_rollback",rollbackId=state["rollbackId"],expectedRevision=state["currentRevision"],acknowledgeRollback=True)
        assert rolled["status"]=="rolled_back" and (root/"other.dm").read_bytes()==signature_original,rolled
        assert call("dm_refactor_recovery_discard",rollbackId=state["rollbackId"],acknowledgeDiscard=True)["status"]=="discarded"
        # First write tier: only exact, fully observed DM/DMM candidates.
        typed_move=call("dm_prepare_type_move_patch",path="/datum/type_move_isolated",destinationPath="/datum/type_move_isolated_new")
        assert typed_move["status"]=="review_required" and not typed_move["writesPerformed"],typed_move
        assert len(typed_move["coveredImplicitDependencies"])==18,typed_move
        # A map not in the edited set is still part of the observed snapshot.
        # External modification must invalidate the reviewed receipt.
        typed_plan=typed_move["plan"]
        origin_evidence=typed_move["sourceOriginEvidence"]
        assert origin_evidence["checkedRanges"]==len(typed_plan["dmEdits"]) and origin_evidence["observedOverlaps"]==0,origin_evidence
        assert not origin_evidence["complete"] and not origin_evidence["preprocessorOriginVerified"],origin_evidence
        assert 1<=origin_evidence["requests"]<=origin_evidence["checkedRanges"],origin_evidence
        assert [(row["file"],row["line"],row["startColumn"],row["endColumnExclusive"]) for row in origin_evidence["items"]]==[(row["file"],row["line"],row["startColumn"],row["endColumnExclusive"]) for row in typed_plan["dmEdits"]],origin_evidence
        assert origin_evidence["requests"]<origin_evidence["checkedRanges"],origin_evidence
        typed_hashes={f["file"]:f["afterSha256"] for f in typed_plan["files"]}
        typed_originals={f:(root/f).read_bytes() for f in typed_hashes}
        unrelated_map=root/"type_move_transaction.dmm"
        unrelated_bytes=unrelated_map.read_bytes()
        unrelated_map.write_bytes(unrelated_bytes+b"\n// changed after review\n")
        time.sleep(.3)
        stale_typed=call("dm_apply_type_move_patch",planId=typed_plan["id"],semanticValidationId=typed_plan["semanticValidationId"],expectedAfterHashes=typed_hashes,acknowledgeCoverage=True)
        assert stale_typed["status"] in {"stale","precondition_failed"} and not stale_typed["writesPerformed"],stale_typed
        assert all((root/f).read_bytes()==v for f,v in typed_originals.items())
        assert call("dm_refactor_recovery_status")["status"]=="empty"
        unrelated_map.write_bytes(unrelated_bytes)
        time.sleep(.3)
        call("dm_refresh_index")
        denied_move=call("dm_prepare_type_move_patch",path="/datum/type_move_source",destinationPath="/datum/type_move_destination_parent/moved")
        assert denied_move["status"]=="review_only" and not denied_move["writesPerformed"],denied_move
        prepared_move=call("dm_prepare_type_move_patch",path="/datum/type_move_transaction",destinationPath="/datum/type_move_transaction_new")
        assert prepared_move["status"]=="review_required" and not prepared_move["writesPerformed"],prepared_move
        move_plan=prepared_move["plan"]
        origin_evidence=prepared_move["sourceOriginEvidence"]
        assert origin_evidence["checkedRanges"]==len(move_plan["dmEdits"]) and origin_evidence["observedOverlaps"]==0,origin_evidence
        assert not origin_evidence["complete"] and not origin_evidence["preprocessorOriginVerified"],origin_evidence
        assert 1<=origin_evidence["requests"]<=origin_evidence["checkedRanges"],origin_evidence
        assert [(row["file"],row["line"],row["startColumn"],row["endColumnExclusive"]) for row in origin_evidence["items"]]==[(row["file"],row["line"],row["startColumn"],row["endColumnExclusive"]) for row in move_plan["dmEdits"]],origin_evidence
        move_hashes={f["file"]:f["afterSha256"] for f in move_plan["files"]}
        move_originals={f:(root/f).read_bytes() for f in move_hashes}
        assert len(move_hashes)==2 and len(move_plan["mapEdits"])==1,move_plan
        args=dict(planId=move_plan["id"],semanticValidationId=move_plan["semanticValidationId"],expectedAfterHashes=move_hashes,acknowledgeCoverage=True)
        rejected=call("dm_apply_type_move_patch",**dict(args,semanticValidationId="wrong"))
        assert rejected["detail"]=="semantic_validation_missing_or_mismatched" and not rejected["writesPerformed"],rejected
        rejected=call("dm_apply_type_move_patch",**dict(args,expectedAfterHashes={f:"0"*64 for f in move_hashes}))
        assert rejected["detail"]=="reviewed_after_hash_mismatch" and not rejected["writesPerformed"],rejected
        assert all((root/f).read_bytes()==v for f,v in move_originals.items())
        applied_move=call("dm_apply_type_move_patch",**args)
        assert applied_move["status"]=="applied" and applied_move["replacedFiles"]==2,applied_move
        assert all(hashlib.sha256((root/f).read_bytes()).hexdigest()==v for f,v in move_hashes.items())
        state=call("dm_refactor_recovery_status")
        assert state["status"]=="applied_present" and len(state["files"])==2,state
        assert call("dm_apply_type_move_patch",**args)["status"]=="plan_missing_or_replaced"
        # Reproduce an interrupted mixed-file write without terminating
        # the worker mid-rename: only the DM file retains the applied hash.
        map_name=next(f for f in move_hashes if f.endswith(".dmm"))
        dm_name=next(f for f in move_hashes if f.endswith(".dm"))
        (root/map_name).write_bytes(move_originals[map_name])
        time.sleep(.3)
        mixed=call("dm_refactor_recovery_status")
        assert mixed["status"]=="partially_applied" and mixed["rollbackId"]==state["rollbackId"],mixed
        assert {f["file"]:f["status"] for f in mixed["files"]}=={map_name:"original_present",dm_name:"applied_present"},mixed
        # A third-party map change prevents any rollback write.
        external=move_originals[map_name]+b"\n// external map conflict\n"
        (root/map_name).write_bytes(external)
        time.sleep(.3)
        conflict=call("dm_refactor_recovery_status")
        assert conflict["status"]=="content_conflict",conflict
        rejected=call("dm_refactor_rollback",rollbackId=state["rollbackId"],expectedRevision=conflict["currentRevision"],acknowledgeRollback=True)
        assert rejected["status"]=="precondition_failed" and not rejected["writesPerformed"],rejected
        assert (root/map_name).read_bytes()==external and hashlib.sha256((root/dm_name).read_bytes()).hexdigest()==move_hashes[dm_name]
        (root/map_name).write_bytes(move_originals[map_name])
        time.sleep(.3)
        mixed=call("dm_refactor_recovery_status")
        rolled=call("dm_refactor_rollback",rollbackId=state["rollbackId"],expectedRevision=mixed["currentRevision"],acknowledgeRollback=True)
        assert rolled["status"]=="rolled_back" and rolled["restoredFiles"]==1,rolled
        assert all((root/f).read_bytes()==v for f,v in move_originals.items())
        assert call("dm_refactor_recovery_discard",rollbackId=state["rollbackId"],acknowledgeDiscard=True)["status"]=="discarded"
        # A cross-parent move must review final parent-preserved hashes,
        # not the intermediate path-only hashes from the failing trial.
        parent_move=call("dm_prepare_type_move_patch",path="/datum/type_move_binding_base/leaf",destinationPath="/datum/type_move_binding_destination/leaf")
        assert parent_move["status"]=="review_required" and not parent_move["writesPerformed"],parent_move
        parent_plan=parent_move["plan"]
        origin_evidence=parent_move["sourceOriginEvidence"]
        assert origin_evidence["checkedRanges"]==len(parent_plan["dmEdits"]) and origin_evidence["observedOverlaps"]==0,origin_evidence
        assert not origin_evidence["complete"] and not origin_evidence["preprocessorOriginVerified"],origin_evidence
        assert 1<=origin_evidence["requests"]<=origin_evidence["checkedRanges"],origin_evidence
        assert [(row["file"],row["line"],row["startColumn"],row["endColumnExclusive"]) for row in origin_evidence["items"]]==[(row["file"],row["line"],row["startColumn"],row["endColumnExclusive"]) for row in parent_plan["dmEdits"]],origin_evidence
        assert parent_plan["variant"]=="parent_preserved" and len(parent_plan["parentInsertions"])==1,parent_plan
        assert parent_move["semantic"]["inheritanceTrial"]["projectMaps"]["status"]=="observed_joint_shape_consistent",parent_move
        parent_hashes={f["file"]:f["afterSha256"] for f in parent_plan["files"]}
        parent_before={f:(root/f).read_bytes() for f in parent_hashes}
        parent_args=dict(planId=parent_plan["id"],semanticValidationId=parent_plan["semanticValidationId"],expectedAfterHashes=parent_hashes,acknowledgeCoverage=True)
        intermediate={f["file"]:f.get("pathOnlySha256") or f["afterSha256"] for f in parent_plan["files"]}
        assert intermediate!=parent_hashes,parent_plan
        refused=call("dm_apply_type_move_patch",**dict(parent_args,expectedAfterHashes=intermediate))
        assert refused["detail"]=="reviewed_after_hash_mismatch" and not refused["writesPerformed"],refused
        parent_applied=call("dm_apply_type_move_patch",**parent_args)
        assert parent_applied["status"]=="applied" and parent_applied["replacedFiles"]==2,parent_applied
        assert all(hashlib.sha256((root/f).read_bytes()).hexdigest()==h for f,h in parent_hashes.items())
        assert b"parent_type = /datum/type_move_binding_base" in (root/next(f for f in parent_hashes if f.endswith(".dm"))).read_bytes()
        state=call("dm_refactor_recovery_status")
        restored=call("dm_refactor_rollback",rollbackId=state["rollbackId"],expectedRevision=state["currentRevision"],acknowledgeRollback=True)
        assert restored["status"]=="rolled_back" and restored["restoredFiles"]==2,restored
        assert all((root/f).read_bytes()==v for f,v in parent_before.items())
        assert call("dm_refactor_recovery_discard",rollbackId=state["rollbackId"],acknowledgeDiscard=True)["status"]=="discarded"
        # A relative root and its implicit descendants can participate
        # in the same journaled transaction as absolute DMM references.
        refused_relative=call("dm_prepare_type_move_patch",path="/datum/type_move_relative/child",destinationPath="/datum/type_move_relative_tabs/renamed_child")
        assert refused_relative["status"]=="review_only" and not refused_relative["writesPerformed"],refused_relative
        relative_move=call("dm_prepare_type_move_patch",path="/datum/type_move_relative/child",destinationPath="/datum/type_move_relative/renamed_child")
        assert relative_move["status"]=="review_required" and not relative_move["writesPerformed"],relative_move
        relative_plan=relative_move["plan"]
        origin_evidence=relative_move["sourceOriginEvidence"]
        assert origin_evidence["checkedRanges"]==len(relative_plan["dmEdits"]) and origin_evidence["observedOverlaps"]==0,origin_evidence
        assert not origin_evidence["complete"] and not origin_evidence["preprocessorOriginVerified"],origin_evidence
        assert 1<=origin_evidence["requests"]<=origin_evidence["checkedRanges"],origin_evidence
        assert [(row["file"],row["line"],row["startColumn"],row["endColumnExclusive"]) for row in origin_evidence["items"]]==[(row["file"],row["line"],row["startColumn"],row["endColumnExclusive"]) for row in relative_plan["dmEdits"]],origin_evidence
        assert relative_plan["variant"]=="path_only" and len(relative_plan["dmEdits"])==1 and len(relative_plan["mapEdits"])==2,relative_plan
        relative_hashes={f["file"]:f["afterSha256"] for f in relative_plan["files"]}
        relative_before={f:(root/f).read_bytes() for f in relative_hashes}
        relative_args=dict(planId=relative_plan["id"],semanticValidationId=relative_plan["semanticValidationId"],expectedAfterHashes=relative_hashes,acknowledgeCoverage=True)
        assert call("dm_refactor_recovery_status")["status"]=="empty"
        applied=call("dm_apply_type_move_patch",**relative_args)
        assert applied["status"]=="applied" and applied["replacedFiles"]==2,applied
        assert all(hashlib.sha256((root/f).read_bytes()).hexdigest()==v for f,v in relative_hashes.items())
        relative_dm=next(f for f in relative_hashes if f.endswith(".dm"))
        relative_map=next(f for f in relative_hashes if f.endswith(".dmm"))
        relative_edit=relative_plan["dmEdits"][0]
        assert relative_edit["file"]==relative_dm and relative_edit["expectedText"]=="child" and relative_edit["newText"]=="renamed_child",relative_edit
        relative_lines=relative_before[relative_dm].splitlines(keepends=True)
        edit_line=relative_edit["line"]-1
        left=relative_edit["startColumn"]-1
        right=relative_edit["endColumnExclusive"]-1
        assert relative_lines[edit_line][left:right]==b"child",relative_edit
        relative_lines[edit_line]=relative_lines[edit_line][:left]+b"renamed_child"+relative_lines[edit_line][right:]
        assert (root/relative_dm).read_bytes()==b"".join(relative_lines)
        assert b"/datum/type_move_relative/renamed_child/grandchild" in (root/relative_map).read_bytes()
        state=call("dm_refactor_recovery_status")
        restored=call("dm_refactor_rollback",rollbackId=state["rollbackId"],expectedRevision=state["currentRevision"],acknowledgeRollback=True)
        assert restored["status"]=="rolled_back" and restored["restoredFiles"]==2,restored
        assert all((root/f).read_bytes()==v for f,v in relative_before.items())
        assert call("dm_refactor_recovery_discard",rollbackId=state["rollbackId"],acknowledgeDiscard=True)["status"]=="discarded"
        # A corrupt persistent journal must produce explicit structured
        # errors and must never be deleted or silently replaced.
        assert call("dm_refactor_recovery_status")["status"]=="empty"
        locks=list(Path(journal_dir).glob("dm-mcp-rename-*.json.lock"))
        assert len(locks)==1,locks
        journal_file=locks[0].with_suffix("")
        journal_file.write_text("{not-json",encoding="utf-8")
        corrupt=call("dm_refactor_recovery_status")
        assert corrupt["status"]=="journal_unreadable_or_corrupt" and not corrupt["writesPerformed"],corrupt
        current=call("dm_index_status")["revision"]
        corrupt_rollback=call("dm_refactor_rollback",rollbackId="0"*32,expectedRevision=current,acknowledgeRollback=True)
        assert corrupt_rollback["status"]=="precondition_failed" and not corrupt_rollback["writesPerformed"] and not corrupt_rollback["journalRemoved"],corrupt_rollback
        assert "recovery_journal_unreadable_or_corrupt" in corrupt_rollback["detail"],corrupt_rollback
        corrupt_discard=call("dm_refactor_recovery_discard",rollbackId="0"*32,acknowledgeDiscard=True)
        assert corrupt_discard["status"]=="journal_unreadable_or_corrupt" and not corrupt_discard["journalRemoved"],corrupt_discard
        assert journal_file.exists()
        # Wrong JSON value kinds are also corruption, not a host exception.
        journal_file.write_text(json.dumps({"sha256":"0"*64,"payload":5}),encoding="utf-8")
        wrong_kind=call("dm_refactor_recovery_status")
        assert wrong_kind["status"]=="journal_unreadable_or_corrupt",wrong_kind
        assert journal_file.exists()
        journal_file.unlink()
        assert call("dm_refactor_recovery_status")["status"]=="empty"
        # A bounded source-origin scan that reports incomplete coverage must
        # fail closed: no overlap was observed, but no write receipt may be
        # issued for a range on a physical line longer than the scanner's
        # supported 2048-byte invocation line. This line is valid DM and the
        # ordinary lines in the same plan would have passed.
        long_line="    long_origin_value = long_origin_value + 1"+" "*2100
        (root/"long_origin.dm").write_text(
            "/proc/long_origin_probe()\n"
            "    var/long_origin_value = 1\n"
            f"{long_line}\n"
            "    return long_origin_value\n",encoding="utf-8")
        with (root/"probe.dme").open("a",encoding="utf-8") as dme:
            dme.write('#include "long_origin.dm"\n')
        time.sleep(.3)
        call("dm_refresh_index")
        long_plan=call("dm_prepare_rename_patch",file="long_origin.dm",line=2,column=10,newName="long_origin_renamed")
        assert long_plan["status"]=="review_required",long_plan
        plan=long_plan["plan"]
        ids=[e["id"] for e in plan["edits"]]
        assert len(ids)==4,plan
        long_before=(root/"long_origin.dm").read_bytes()
        long_validation=call("dm_validate_rename_patch",planId=plan["id"],editIds=ids)
        evidence=long_validation["sourceOriginEvidence"]
        assert evidence["failure"]=="source_origin_incomplete",evidence
        assert evidence["observedOverlaps"]==0 and evidence["incompleteRanges"]>=1,evidence
        assert evidence["failedRange"]["line"]==3,evidence
        semantic=long_validation["semanticValidation"]
        assert semantic["status"]=="source_origin_incomplete" and not semantic["eligible"],semantic
        long_apply=call("dm_apply_rename_patch",planId=plan["id"],editIds=ids,
            expectedAfterSha256=long_validation["files"][0]["afterSha256"],
            acknowledgePartialRename=True,semanticValidationId=semantic["id"])
        assert long_apply["status"]=="precondition_failed" and not long_apply["writesPerformed"],long_apply
        assert (root/"long_origin.dm").read_bytes()==long_before
        # Real process-death recovery: kill the host immediately after the
        # first completed file move in a two-file persistent transaction.
        # The second file must remain untouched and the restarted host must
        # expose the mixed state and restore both exact originals.
        restart_host({"DM_MCP_TEST_CRASH_AFTER_REFACTOR_WRITES":"1"})
        forward_plan=strict_plan("strict_multi_value","strict_crash_forward",referenceFiles=["other.dm"])
        forward_ids=[e["id"] for e in forward_plan["edits"]]
        forward_validation=call("dm_validate_rename_patch",planId=forward_plan["id"],editIds=forward_ids)
        assert forward_validation["status"]=="text_preconditions_verified" and len(forward_validation["files"])==2,forward_validation
        assert forward_validation["semanticValidation"]["eligible"],forward_validation
        forward_hashes={f["file"]:f["afterSha256"] for f in forward_validation["files"]}
        forward_before={f:(root/f).read_bytes() for f in forward_hashes}
        assert call("dm_refactor_recovery_status")["status"]=="empty"
        run_tool_expecting_crash("dm_apply_rename_transaction",dict(
            planId=forward_plan["id"],editIds=forward_ids,expectedAfterHashes=forward_hashes,
            acknowledgePartialRename=True,semanticValidationId=forward_validation["semanticValidation"]["id"]))
        forward_updated=[f for f in forward_hashes if hashlib.sha256((root/f).read_bytes()).hexdigest()==forward_hashes[f]]
        assert len(forward_updated)==1,forward_updated
        restart_host()
        state=call("dm_refactor_recovery_status")
        assert state["status"]=="partially_applied" and state["rollbackId"],state
        rows={r["file"]:r["status"] for r in state["files"]}
        assert rows[forward_updated[0]]=="applied_present",rows
        assert [r["status"] for r in state["files"] if r["file"]!=forward_updated[0]]==["original_present"],rows
        restored=call("dm_refactor_rollback",rollbackId=state["rollbackId"],expectedRevision=state["currentRevision"],acknowledgeRollback=True)
        assert restored["status"]=="rolled_back" and restored["restoredFiles"]==1,restored
        assert all((root/f).read_bytes()==v for f,v in forward_before.items())
        assert call("dm_refactor_recovery_status")["status"]=="original_present"
        assert call("dm_refactor_recovery_discard",rollbackId=state["rollbackId"],acknowledgeDiscard=True)["status"]=="discarded"
        assert call("dm_refactor_recovery_status")["status"]=="empty"
        # Also interrupt rollback itself after one restored file. The
        # retained receipt must allow an explicit retry to restore the
        # remaining applied file without losing either original byte.
        rollback_plan=strict_plan("strict_multi_value","strict_crash_rollback",referenceFiles=["other.dm"])
        rollback_ids=[e["id"] for e in rollback_plan["edits"]]
        rollback_validation=call("dm_validate_rename_patch",planId=rollback_plan["id"],editIds=rollback_ids)
        assert rollback_validation["semanticValidation"]["eligible"],rollback_validation
        rollback_hashes={f["file"]:f["afterSha256"] for f in rollback_validation["files"]}
        rollback_before={f:(root/f).read_bytes() for f in rollback_hashes}
        applied=call("dm_apply_rename_transaction",planId=rollback_plan["id"],editIds=rollback_ids,
            expectedAfterHashes=rollback_hashes,acknowledgePartialRename=True,
            semanticValidationId=rollback_validation["semanticValidation"]["id"])
        assert applied["status"]=="applied" and applied["replacedFiles"]==2,applied
        rollback_id=applied["rollbackId"]
        assert all(hashlib.sha256((root/f).read_bytes()).hexdigest()==h for f,h in rollback_hashes.items())
        restart_host({"DM_MCP_TEST_CRASH_AFTER_REFACTOR_WRITES":"1"})
        state=call("dm_refactor_recovery_status")
        assert state["status"]=="applied_present" and state["rollbackId"]==rollback_id,state
        run_tool_expecting_crash("dm_refactor_rollback",dict(rollbackId=rollback_id,
            expectedRevision=state["currentRevision"],acknowledgeRollback=True))
        rollback_restored=[f for f in rollback_hashes if (root/f).read_bytes()==rollback_before[f]]
        rollback_left=[f for f in rollback_hashes if f not in rollback_restored]
        assert len(rollback_restored)==1 and len(rollback_left)==1,(rollback_restored,rollback_left)
        assert hashlib.sha256((root/rollback_left[0]).read_bytes()).hexdigest()==rollback_hashes[rollback_left[0]]
        restart_host()
        state=call("dm_refactor_recovery_status")
        assert state["status"]=="partially_applied" and state["rollbackId"]==rollback_id,state
        retried=call("dm_refactor_rollback",rollbackId=rollback_id,expectedRevision=state["currentRevision"],acknowledgeRollback=True)
        assert retried["status"]=="rolled_back" and retried["restoredFiles"]==1,retried
        assert all((root/f).read_bytes()==v for f,v in rollback_before.items())
        assert call("dm_refactor_recovery_status")["status"]=="original_present"
        assert call("dm_refactor_recovery_discard",rollbackId=rollback_id,acknowledgeDiscard=True)["status"]=="discarded"
        assert call("dm_refactor_recovery_status")["status"]=="empty"
        # A real idle native semantic worker crash must be detected on the
        # next request, discard the old worker/cache and return a fresh result
        # from a newly started worker.
        initial_search=call("dm_search_symbols",query="long_origin")
        assert initial_search["backend"]=="native" and any(v["name"]=="long_origin_probe" for v in initial_search["items"]),initial_search
        old_graph_pid=call("dm_get_performance")["processes"]["semanticWorker"]["pid"]
        old_graph_starts=call("dm_index_status")["graphStarts"]
        kill_pid(old_graph_pid)
        time.sleep(.2)
        revived_search=call("dm_search_symbols",query="long_origin")
        assert revived_search["backend"]=="native" and any(v["name"]=="long_origin_probe" for v in revived_search["items"]),revived_search
        revived_status=call("dm_index_status")
        assert revived_status["graphStarts"]==old_graph_starts+1 and not revived_status["graphDirty"],revived_status
        revived_graph_pid=call("dm_get_performance")["processes"]["semanticWorker"]["pid"]
        assert revived_graph_pid!=old_graph_pid,(old_graph_pid,revived_graph_pid)
        # Fault-injected native worker death before the first query is
        # retried once transparently with a fresh worker.
        restart_host({"DM_MCP_TEST_KILL_NATIVE_WORKER_QUERIES":"1"})
        transparent=call("dm_search_symbols",query="long_origin")
        assert transparent.get("backend")=="native" and any(v["name"]=="long_origin_probe" for v in transparent["items"]),transparent
        assert "error" not in transparent,transparent
        transparent_status=call("dm_index_status")
        assert transparent_status["graphStarts"]==2 and not transparent_status["graphDirty"],transparent_status
        # If the worker fails again during the bounded retry, return a
        # structured error with the current revision; the next request still
        # recovers with a fresh worker.
        restart_host({"DM_MCP_TEST_KILL_NATIVE_WORKER_QUERIES":"2"})
        exhausted=call("dm_search_symbols",query="long_origin")
        assert "error" in exhausted and exhausted.get("workerRecoveryAttempted") is True,exhausted
        assert "Native semantic worker failed after automatic restart" in exhausted["error"],exhausted
        exhausted_status=call("dm_index_status")
        assert exhausted_status["graphStarts"]==2,exhausted_status
        after_exhaustion=call("dm_search_symbols",query="long_origin")
        assert "error" not in after_exhaustion and after_exhaustion["backend"]=="native",after_exhaustion
        after_exhaustion_status=call("dm_index_status")
        assert after_exhaustion_status["graphStarts"]==3 and not after_exhaustion_status["graphDirty"],after_exhaustion_status
        # The shared native IPC layer also retries a resource worker once
        # after a query failure and reports a structured error on exhaustion.
        restart_host({"DM_MCP_TEST_KILL_NATIVE_WORKER_QUERIES":"1"})
        map_recovered=call("dm_get_map_info",file="type_move_transaction.dmm",limit=1)
        assert "error" not in map_recovered and map_recovered["tileCount"]==1,map_recovered
        map_recovery_status=call("dm_index_status")
        assert map_recovery_status["resourceStarts"]==2,map_recovery_status
        restart_host({"DM_MCP_TEST_KILL_NATIVE_WORKER_QUERIES":"2"})
        map_failed=call("dm_get_map_info",file="type_move_transaction.dmm",limit=1)
        assert "error" in map_failed and map_failed.get("workerRecoveryAttempted") is True,map_failed
        assert "Native resource worker failed after automatic restart" in map_failed["error"],map_failed
        map_failed_status=call("dm_index_status")
        assert map_failed_status["resourceStarts"]==2,map_failed_status
        map_retried=call("dm_get_map_info",file="type_move_transaction.dmm",limit=1)
        assert "error" not in map_retried and map_retried["tileCount"]==1,map_retried
        map_retried_status=call("dm_index_status")
        assert map_retried_status["resourceStarts"]==3,map_retried_status
        # A hung semantic worker query must hit the bounded host timeout,
        # return a structured timeout error (no transparent retry), discard
        # the worker, and recover with a fresh worker on the next request.
        restart_host({"DM_MCP_TEST_HANG_NATIVE_WORKER_QUERIES":"2"})
        timed_graph_first=call("dm_search_symbols",query="long_origin")
        assert timed_graph_first.get("backend")=="native" and "error" not in timed_graph_first,timed_graph_first
        old_timed_graph_pid=call("dm_get_performance")["processes"]["semanticWorker"]["pid"]
        timed_graph_status=call("dm_index_status")
        assert timed_graph_status["graphStarts"]==1 and not timed_graph_status["graphDirty"],timed_graph_status
        timed_graph=call("dm_get_diagnostics",mode="parse",timeoutSeconds=1)
        assert timed_graph.get("timedOut") is True and timed_graph.get("workerTimedOut") is True,timed_graph
        assert timed_graph.get("gateWaitTimedOut") is False,timed_graph
        assert "Native semantic worker query timed out after 1s" in timed_graph["error"],timed_graph
        timed_graph_after=call("dm_index_status")
        assert timed_graph_after["graphStarts"]==1 and timed_graph_after["graphDirty"],timed_graph_after
        assert timed_graph["revision"]==timed_graph_after["revision"],(timed_graph,timed_graph_after)
        assert call("dm_get_performance")["processes"]["semanticWorker"] is None
        recovered_after_timeout=call("dm_search_symbols",query="long_origin")
        assert recovered_after_timeout.get("backend")=="native" and "error" not in recovered_after_timeout,recovered_after_timeout
        recovered_timeout_status=call("dm_index_status")
        assert recovered_timeout_status["graphStarts"]==2 and not recovered_timeout_status["graphDirty"],recovered_timeout_status
        assert call("dm_get_performance")["processes"]["semanticWorker"]["pid"]!=old_timed_graph_pid
        # The resource worker uses the same bounded no-retry timeout behavior.
        restart_host({"DM_MCP_TEST_HANG_NATIVE_WORKER_QUERIES":"1","DM_MCP_TEST_RESOURCE_TIMEOUT_SECONDS":"1"})
        timed_map=call("dm_get_map_info",file="type_move_transaction.dmm",limit=1)
        assert "error" in timed_map and timed_map.get("timedOut") is True and timed_map.get("workerTimedOut") is True,timed_map
        assert "Native resource worker query timed out" in timed_map["error"],timed_map
        timed_map_status=call("dm_index_status")
        assert timed_map_status["resourceStarts"]==1 and not timed_map_status["resourceAlive"],timed_map_status
        assert call("dm_get_performance")["processes"]["resourceWorker"] is None
        recovered_timed_map=call("dm_get_map_info",file="type_move_transaction.dmm",limit=1)
        assert "error" not in recovered_timed_map and recovered_timed_map["tileCount"]==1,recovered_timed_map
        recovered_map_status=call("dm_index_status")
        assert recovered_map_status["resourceStarts"]==2 and recovered_map_status["resourceAlive"],recovered_map_status
        # A genuinely wedged native semantic process (OS-suspended, not a
        # host-side hook) must hit the bounded timeout and be terminated before
        # the structured error is returned.
        restart_host()
        suspended_warm=call("dm_search_symbols",query="long_origin")
        assert suspended_warm.get("backend")=="native" and "error" not in suspended_warm,suspended_warm
        suspended_pid=call("dm_get_performance")["processes"]["semanticWorker"]["pid"]
        suspended_starts=call("dm_index_status")["graphStarts"]
        suspend_pid(suspended_pid)
        wedged_semantic=call("dm_get_diagnostics",mode="parse",timeoutSeconds=1)
        assert wedged_semantic.get("timedOut") is True and wedged_semantic.get("workerTimedOut") is True,wedged_semantic
        assert "Native semantic worker query timed out after 1s" in wedged_semantic["error"],wedged_semantic
        wait_process_dead(suspended_pid)
        wedged_semantic_status=call("dm_index_status")
        assert wedged_semantic_status["graphStarts"]==suspended_starts and wedged_semantic_status["graphDirty"],wedged_semantic_status
        assert call("dm_get_performance")["processes"]["semanticWorker"] is None
        after_wedged_semantic=call("dm_search_symbols",query="long_origin")
        assert after_wedged_semantic.get("backend")=="native" and "error" not in after_wedged_semantic,after_wedged_semantic
        after_wedged_semantic_status=call("dm_index_status")
        assert after_wedged_semantic_status["graphStarts"]==suspended_starts+1 and not after_wedged_semantic_status["graphDirty"],after_wedged_semantic_status
        assert call("dm_get_performance")["processes"]["semanticWorker"]["pid"]!=suspended_pid
        # The same real OS-level wedge test for an independently suspended
        # resource worker using a one-second test timeout.
        restart_host({"DM_MCP_TEST_RESOURCE_TIMEOUT_SECONDS":"1"})
        warm_map=call("dm_get_map_info",file="type_move_transaction.dmm",limit=1)
        assert "error" not in warm_map and warm_map["tileCount"]==1,warm_map
        suspended_resource_pid=call("dm_get_performance")["processes"]["resourceWorker"]["pid"]
        suspended_resource_starts=call("dm_index_status")["resourceStarts"]
        suspend_pid(suspended_resource_pid)
        wedged_resource=call("dm_get_map_info",file="type_move_transaction.dmm",limit=1)
        assert "error" in wedged_resource and wedged_resource.get("timedOut") is True and wedged_resource.get("workerTimedOut") is True,wedged_resource
        assert "Native resource worker query timed out" in wedged_resource["error"],wedged_resource
        wait_process_dead(suspended_resource_pid)
        wedged_resource_status=call("dm_index_status")
        assert wedged_resource_status["resourceStarts"]==suspended_resource_starts and not wedged_resource_status["resourceAlive"],wedged_resource_status
        assert call("dm_get_performance")["processes"]["resourceWorker"] is None
        after_wedged_resource=call("dm_get_map_info",file="type_move_transaction.dmm",limit=1)
        assert "error" not in after_wedged_resource and after_wedged_resource["tileCount"]==1,after_wedged_resource
        after_wedged_resource_status=call("dm_index_status")
        assert after_wedged_resource_status["resourceStarts"]==suspended_resource_starts+1 and after_wedged_resource_status["resourceAlive"],after_wedged_resource_status
        assert call("dm_get_performance")["processes"]["resourceWorker"]["pid"]!=suspended_resource_pid
        # Force-kill the MCP Host itself while a request and worker are
        # active. The native worker observes stdin EOF and exits promptly
        # rather than remaining as an orphan process.
        restart_host({"DM_MCP_TEST_HANG_NATIVE_WORKER_QUERIES":"2"})
        forced_warm=call("dm_search_symbols",query="long_origin")
        assert forced_warm.get("backend")=="native" and "error" not in forced_warm,forced_warm
        forced_worker_pid=call("dm_get_performance")["processes"]["semanticWorker"]["pid"]
        seq+=1
        p.stdin.write(json.dumps(dict(jsonrpc="2.0",id=seq,method="tools/call",
            params=dict(name="dm_get_diagnostics",arguments=dict(mode="parse",timeoutSeconds=300))))+"\n");p.stdin.flush()
        time.sleep(.2)
        p.kill();p.wait(timeout=5)
        wait_process_dead(forced_worker_pid)
        # Stronger containment case: the native worker is OS-suspended and the
        # MCP Host is force-killed while a request is pending. OS containment
        # (Windows job object / Linux parent-death signal) must still terminate
        # the suspended worker instead of leaving it orphaned.
        restart_host({"DM_MCP_TEST_HANG_NATIVE_WORKER_QUERIES":"2"})
        contained_warm=call("dm_search_symbols",query="long_origin")
        assert contained_warm.get("backend")=="native" and "error" not in contained_warm,contained_warm
        contained_worker_pid=call("dm_get_performance")["processes"]["semanticWorker"]["pid"]
        seq+=1
        p.stdin.write(json.dumps(dict(jsonrpc="2.0",id=seq,method="tools/call",
            params=dict(name="dm_get_diagnostics",arguments=dict(mode="parse",timeoutSeconds=300))))+"\n");p.stdin.flush()
        time.sleep(.2)
        suspend_pid(contained_worker_pid)
        assert process_alive(contained_worker_pid),contained_worker_pid
        p.kill();p.wait(timeout=5)
        wait_process_dead(contained_worker_pid,5)
        # A real client notifications/cancelled message must cancel an
        # in-flight hung semantic query, release the workspace gate, discard
        # its worker and let the next request start a fresh worker.
        restart_host({"DM_MCP_TEST_HANG_NATIVE_WORKER_QUERIES":"2"})
        warm_cancel=call("dm_search_symbols",query="long_origin")
        assert warm_cancel.get("backend")=="native" and "error" not in warm_cancel,warm_cancel
        warm_status=call("dm_index_status")
        assert warm_status["graphStarts"]==1 and not warm_status["graphDirty"],warm_status
        seq+=1
        cancel_id=seq
        p.stdin.write(json.dumps(dict(jsonrpc="2.0",id=cancel_id,method="tools/call",
            params=dict(name="dm_get_diagnostics",arguments=dict(mode="parse",timeoutSeconds=300))))+"\n");p.stdin.flush()
        time.sleep(.3)
        p.stdin.write(json.dumps(dict(jsonrpc="2.0",method="notifications/cancelled",
            params=dict(requestId=cancel_id,reason="navigation cancellation test")))+"\n");p.stdin.flush()
        cancel_status=call("dm_index_status")
        assert cancel_status["graphStarts"]==1 and cancel_status["graphDirty"],cancel_status
        cancel_perf=call("dm_get_performance")
        assert cancel_perf["processes"]["semanticWorker"] is None,cancel_perf
        cancel_ops={v["operation"]:v for v in cancel_perf["operations"]}
        assert cancel_ops["graph/diagnostics"]["faulted"]>=1 and cancel_ops["graph/diagnostics"]["inFlight"]==0,cancel_ops.get("graph/diagnostics")
        after_cancel=call("dm_search_symbols",query="long_origin")
        assert after_cancel.get("backend")=="native" and "error" not in after_cancel,after_cancel
        after_cancel_status=call("dm_index_status")
        assert after_cancel_status["graphStarts"]==2 and not after_cancel_status["graphDirty"],after_cancel_status
        # Closing MCP stdin while a semantic request is in flight must cancel
        # the linked tool token and let the host exit promptly instead of
        # waiting for a potentially much longer internal query timeout.
        restart_host({"DM_MCP_TEST_HANG_NATIVE_WORKER_QUERIES":"2"})
        warm_shutdown=call("dm_search_symbols",query="long_origin")
        assert warm_shutdown.get("backend")=="native" and "error" not in warm_shutdown,warm_shutdown
        seq+=1
        shutdown_request_id=seq
        p.stdin.write(json.dumps(dict(jsonrpc="2.0",id=shutdown_request_id,method="tools/call",
            params=dict(name="dm_get_diagnostics",arguments=dict(mode="parse",timeoutSeconds=300))))+"\n");p.stdin.flush()
        time.sleep(.3)
        shutdown_started=time.monotonic()
        p.stdin.close()
        try:shutdown_code=p.wait(timeout=10)
        except subprocess.TimeoutExpired:
            p.kill();p.wait(timeout=5)
            raise AssertionError("MCP host did not exit while cancelling an in-flight request on stdin close")
        assert shutdown_code==0,(shutdown_code,time.monotonic()-shutdown_started)
        # Call-tool concurrency admission is bounded with zero queued calls:
        # while one hung request occupies the single configured slot, another
        # call fails immediately with structured tool_concurrency_limit JSON.
        # Cancelling the holder must release the slot for the next call.
        concurrency_marker=root/"concurrency_admission.signal"
        restart_host({"DM_MCP_TEST_HANG_NATIVE_WORKER_QUERIES":"2","DM_MCP_MAX_CONCURRENT_TOOL_CALLS":"1",
            "DM_MCP_TEST_HANG_SIGNAL_FILE":str(concurrency_marker)})
        concurrency_warm=call("dm_search_symbols",query="long_origin")
        assert concurrency_warm.get("backend")=="native" and "error" not in concurrency_warm,concurrency_warm
        seq+=1
        held_request_id=seq
        p.stdin.write(json.dumps(dict(jsonrpc="2.0",id=held_request_id,method="tools/call",
            params=dict(name="dm_get_diagnostics",arguments=dict(mode="parse",timeoutSeconds=300))))+"\n");p.stdin.flush()
        wait_for_signal(concurrency_marker)
        seq+=1
        probe_id=seq
        p.stdin.write(json.dumps(dict(jsonrpc="2.0",id=probe_id,method="tools/call",
            params=dict(name="dm_index_status",arguments={})))+"\n");p.stdin.flush()
        while True:
            probe_resource=q.get(timeout=10)
            assert probe_resource is not None,"MCP exited during concurrency probe"
            if probe_resource.get("id")==probe_id:break
        assert probe_resource["result"].get("isError"),probe_resource
        rejected_concurrency=json.loads(probe_resource["result"]["content"][0]["text"])
        assert rejected_concurrency.get("code")=="tool_concurrency_limit",rejected_concurrency
        assert rejected_concurrency["maxConcurrentCalls"]==1 and rejected_concurrency["queued"] is False,rejected_concurrency
        p.stdin.write(json.dumps(dict(jsonrpc="2.0",method="notifications/cancelled",
            params=dict(requestId=held_request_id,reason="release tool admission slot")))+"\n");p.stdin.flush()
        # Wait for the admission slot to be released by polling with real tool
        # calls rather than a fixed delay: rejected probes mean the cancelled
        # holder has not finished releasing its slot yet.
        released_status=None
        release_deadline=time.monotonic()+5
        while time.monotonic()<release_deadline:
            seq+=1
            release_probe_id=seq
            p.stdin.write(json.dumps(dict(jsonrpc="2.0",id=release_probe_id,method="tools/call",
                params=dict(name="dm_index_status",arguments={})))+"\n");p.stdin.flush()
            while True:
                release_resource=q.get(timeout=10)
                assert release_resource is not None,"MCP exited during admission release probe"
                if release_resource.get("id")==release_probe_id:break
            if not release_resource["result"].get("isError"):
                released_status=json.loads(release_resource["result"]["content"][0]["text"])
                break
            release_error=json.loads(release_resource["result"]["content"][0]["text"])
            assert release_error.get("code")=="tool_concurrency_limit",release_error
        assert released_status is not None and released_status["revision"]>=0,released_status
        # A configured input frame ceiling accepts normal tool traffic but a
        # single oversized stdin line triggers transport shutdown instead of
        # allowing unbounded SDK line buffering.
        restart_host({"DM_MCP_MAX_MCP_INPUT_FRAME_BYTES":"1024"})
        small_limit_status=call("dm_index_status")
        assert small_limit_status["revision"]>=0,small_limit_status
        try:
            p.stdin.write("x"*4096+"\n");p.stdin.flush()
        except (BrokenPipeError,OSError):
            pass
        try:oversized_code=p.wait(timeout=10)
        except subprocess.TimeoutExpired:
            p.kill();p.wait(timeout=5)
            raise AssertionError("MCP host did not exit after an oversized input frame")
        assert oversized_code==0,oversized_code
        # End-to-end corrupted worker responses: mutate the real process
        # stdout stream once for the first query, then verify the host discards
        # that worker and transparently retries on a freshly initialized one.
        for corruption_mode in ("malformed","oversized","truncated","missing_result","nonobject"):
            restart_host({"DM_MCP_TEST_CORRUPT_NATIVE_WORKER_RESPONSES":corruption_mode})
            recovered_corrupt=call("dm_search_symbols",query="long_origin")
            assert recovered_corrupt.get("backend")=="native" and "error" not in recovered_corrupt,(\
                corruption_mode,recovered_corrupt)
            assert any(v["name"]=="long_origin_probe" for v in recovered_corrupt["items"]),(\
                corruption_mode,recovered_corrupt)
            corrupt_status=call("dm_index_status")
            assert corrupt_status["graphStarts"]==2 and not corrupt_status["graphDirty"],(\
                corruption_mode,corrupt_status)
            corrupt_perf=call("dm_get_performance")
            assert corrupt_perf["processes"]["semanticWorker"] is not None and \
                corrupt_perf["processes"]["semanticWorker"]["workingSetBytes"]>0,(corruption_mode,corrupt_perf)
        # The same end-to-end response corruption through a real resource
        # worker must transparently replace it, including a result-less frame
        # that the host could otherwise mistake for a successful response.
        for corruption_mode in ("malformed","oversized","truncated","missing_result","nonobject"):
            restart_host({"DM_MCP_TEST_CORRUPT_NATIVE_WORKER_RESPONSES":corruption_mode})
            recovered_map_corrupt=call("dm_get_map_info",file="type_move_transaction.dmm",limit=1)
            assert "error" not in recovered_map_corrupt and recovered_map_corrupt["tileCount"]==1,(\
                corruption_mode,recovered_map_corrupt)
            corrupt_resource_status=call("dm_index_status")
            assert corrupt_resource_status["resourceStarts"]==2 and corrupt_resource_status["resourceAlive"],(\
                corruption_mode,corrupt_resource_status)
            corrupt_resource_perf=call("dm_get_performance")
            assert corrupt_resource_perf["processes"]["resourceWorker"] is not None and \
                corrupt_resource_perf["processes"]["resourceWorker"]["workingSetBytes"]>0,(\
                    corruption_mode,corrupt_resource_perf)
        # Two consecutive corrupted responses exhaust the single bounded retry
        # for both worker kinds and the next request still recovers.
        restart_host({"DM_MCP_TEST_CORRUPT_NATIVE_WORKER_RESPONSES":"malformed:2"})
        semantic_corrupt_exhausted=call("dm_search_symbols",query="long_origin")
        assert "error" in semantic_corrupt_exhausted and semantic_corrupt_exhausted.get("workerRecoveryAttempted") is True,semantic_corrupt_exhausted
        assert "Native semantic worker failed after automatic restart" in semantic_corrupt_exhausted["error"],semantic_corrupt_exhausted
        semantic_corrupt_exhausted_status=call("dm_index_status")
        assert semantic_corrupt_exhausted_status["graphStarts"]==2 and semantic_corrupt_exhausted_status["graphDirty"],semantic_corrupt_exhausted_status
        after_semantic_corrupt_exhaustion=call("dm_search_symbols",query="long_origin")
        assert "error" not in after_semantic_corrupt_exhaustion and after_semantic_corrupt_exhaustion["backend"]=="native",after_semantic_corrupt_exhaustion
        after_semantic_corrupt_exhaustion_status=call("dm_index_status")
        assert after_semantic_corrupt_exhaustion_status["graphStarts"]==3 and not after_semantic_corrupt_exhaustion_status["graphDirty"],after_semantic_corrupt_exhaustion_status
        restart_host({"DM_MCP_TEST_CORRUPT_NATIVE_WORKER_RESPONSES":"missing_result:2"})
        resource_corrupt_exhausted=call("dm_get_map_info",file="type_move_transaction.dmm",limit=1)
        assert "error" in resource_corrupt_exhausted and resource_corrupt_exhausted.get("workerRecoveryAttempted") is True,resource_corrupt_exhausted
        assert "Native resource worker failed after automatic restart" in resource_corrupt_exhausted["error"],resource_corrupt_exhausted
        resource_corrupt_exhausted_status=call("dm_index_status")
        assert resource_corrupt_exhausted_status["resourceStarts"]==2 and not resource_corrupt_exhausted_status["resourceAlive"],resource_corrupt_exhausted_status
        after_resource_corrupt_exhaustion=call("dm_get_map_info",file="type_move_transaction.dmm",limit=1)
        assert "error" not in after_resource_corrupt_exhaustion and after_resource_corrupt_exhaustion["tileCount"]==1,after_resource_corrupt_exhaustion
        after_resource_corrupt_exhaustion_status=call("dm_index_status")
        assert after_resource_corrupt_exhaustion_status["resourceStarts"]==3 and after_resource_corrupt_exhaustion_status["resourceAlive"],after_resource_corrupt_exhaustion_status
        # Corruption during worker initialization (before the first Query) uses
        # the same bounded recovery: one transparent retry and a structured
        # error plus fresh-worker recovery after exhaustion.
        restart_host({"DM_MCP_TEST_CORRUPT_NATIVE_WORKER_INITIALIZATIONS":"malformed"})
        semantic_init_recovered=call("dm_search_symbols",query="long_origin")
        assert "error" not in semantic_init_recovered and semantic_init_recovered["backend"]=="native",semantic_init_recovered
        semantic_init_recovered_status=call("dm_index_status")
        assert semantic_init_recovered_status["graphStarts"]==2 and not semantic_init_recovered_status["graphDirty"],semantic_init_recovered_status
        restart_host({"DM_MCP_TEST_CORRUPT_NATIVE_WORKER_INITIALIZATIONS":"truncated:2"})
        semantic_init_exhausted=call("dm_search_symbols",query="long_origin")
        assert "error" in semantic_init_exhausted and semantic_init_exhausted.get("workerRecoveryAttempted") is True,semantic_init_exhausted
        assert "Native semantic worker failed after automatic restart" in semantic_init_exhausted["error"],semantic_init_exhausted
        semantic_init_exhausted_status=call("dm_index_status")
        assert semantic_init_exhausted_status["graphStarts"]==2 and semantic_init_exhausted_status["graphDirty"],semantic_init_exhausted_status
        after_semantic_init_exhaustion=call("dm_search_symbols",query="long_origin")
        assert "error" not in after_semantic_init_exhaustion and after_semantic_init_exhaustion["backend"]=="native",after_semantic_init_exhaustion
        assert call("dm_index_status")["graphStarts"]==3
        restart_host({"DM_MCP_TEST_CORRUPT_NATIVE_WORKER_INITIALIZATIONS":"truncated"})
        resource_init_recovered=call("dm_get_map_info",file="type_move_transaction.dmm",limit=1)
        assert "error" not in resource_init_recovered and resource_init_recovered["tileCount"]==1,resource_init_recovered
        resource_init_recovered_status=call("dm_index_status")
        assert resource_init_recovered_status["resourceStarts"]==2 and resource_init_recovered_status["resourceAlive"],resource_init_recovered_status
        restart_host({"DM_MCP_TEST_CORRUPT_NATIVE_WORKER_INITIALIZATIONS":"missing_result:2"})
        resource_init_exhausted=call("dm_get_map_info",file="type_move_transaction.dmm",limit=1)
        assert "error" in resource_init_exhausted and resource_init_exhausted.get("workerRecoveryAttempted") is True,resource_init_exhausted
        assert "Native resource worker failed after automatic restart" in resource_init_exhausted["error"],resource_init_exhausted
        resource_init_exhausted_status=call("dm_index_status")
        assert resource_init_exhausted_status["resourceStarts"]==2 and not resource_init_exhausted_status["resourceAlive"],resource_init_exhausted_status
        after_resource_init_exhaustion=call("dm_get_map_info",file="type_move_transaction.dmm",limit=1)
        assert "error" not in after_resource_init_exhaustion and after_resource_init_exhaustion["tileCount"]==1,after_resource_init_exhaustion
        assert call("dm_index_status")["resourceStarts"]==3
        # A request that times out waiting for the workspace gate is distinct
        # from a hung active query: it starts no worker query and does not
        # discard the live worker. The operator-only hang marker makes the
        # gate-holder readiness deterministic instead of using a fixed sleep.
        semantic_gate_marker=root/"semantic_gate_wait.signal"
        restart_host({"DM_MCP_TEST_HANG_NATIVE_WORKER_QUERIES":"2","DM_MCP_TEST_HANG_SIGNAL_FILE":str(semantic_gate_marker)})
        gate_warm=call("dm_search_symbols",query="long_origin")
        assert "error" not in gate_warm and gate_warm["backend"]=="native",gate_warm
        gate_warm_pid=call("dm_get_performance")["processes"]["semanticWorker"]["pid"]
        gate_warm_starts=call("dm_index_status")["graphStarts"]
        seq+=1
        gate_held_id=seq
        p.stdin.write(json.dumps(dict(jsonrpc="2.0",id=gate_held_id,method="tools/call",
            params=dict(name="dm_get_diagnostics",arguments=dict(mode="parse",timeoutSeconds=300))))+"\n");p.stdin.flush()
        wait_for_signal(semantic_gate_marker)
        semantic_gate_timeout=call("dm_get_diagnostics",mode="parse",timeoutSeconds=1)
        assert semantic_gate_timeout.get("timedOut") is True and semantic_gate_timeout.get("gateWaitTimedOut") is True,semantic_gate_timeout
        assert semantic_gate_timeout.get("workerTimedOut") is False,semantic_gate_timeout
        assert "waiting for workspace gate" in semantic_gate_timeout["error"],semantic_gate_timeout
        assert process_alive(gate_warm_pid),("semantic worker discarded by gate wait timeout",gate_warm_pid)
        p.stdin.write(json.dumps(dict(jsonrpc="2.0",method="notifications/cancelled",
            params=dict(requestId=gate_held_id,reason="release workspace gate after timeout test")))+"\n");p.stdin.flush()
        semantic_gate_status=call("dm_index_status")
        assert semantic_gate_status["graphStarts"]==gate_warm_starts and semantic_gate_status["graphDirty"],semantic_gate_status
        after_semantic_gate=call("dm_search_symbols",query="long_origin")
        assert "error" not in after_semantic_gate and after_semantic_gate["backend"]=="native",after_semantic_gate
        assert call("dm_index_status")["graphStarts"]==gate_warm_starts+1
        resource_gate_marker=root/"resource_gate_wait.signal"
        restart_host({"DM_MCP_TEST_HANG_NATIVE_WORKER_QUERIES":"2","DM_MCP_TEST_HANG_SIGNAL_FILE":str(resource_gate_marker),
            "DM_MCP_TEST_RESOURCE_TIMEOUT_SECONDS":"1"})
        resource_gate_warm=call("dm_search_symbols",query="long_origin")
        assert "error" not in resource_gate_warm and resource_gate_warm["backend"]=="native",resource_gate_warm
        resource_gate_warm_pid=call("dm_get_performance")["processes"]["semanticWorker"]["pid"]
        seq+=1
        resource_gate_held_id=seq
        p.stdin.write(json.dumps(dict(jsonrpc="2.0",id=resource_gate_held_id,method="tools/call",
            params=dict(name="dm_get_diagnostics",arguments=dict(mode="parse",timeoutSeconds=300))))+"\n");p.stdin.flush()
        wait_for_signal(resource_gate_marker)
        resource_gate_timeout=call("dm_get_map_info",file="type_move_transaction.dmm",limit=1)
        assert resource_gate_timeout.get("timedOut") is True and resource_gate_timeout.get("gateWaitTimedOut") is True,resource_gate_timeout
        assert resource_gate_timeout.get("workerTimedOut") is False,resource_gate_timeout
        assert "waiting for workspace gate" in resource_gate_timeout["error"],resource_gate_timeout
        assert process_alive(resource_gate_warm_pid),("semantic worker discarded by resource gate wait timeout",resource_gate_warm_pid)
        p.stdin.write(json.dumps(dict(jsonrpc="2.0",method="notifications/cancelled",
            params=dict(requestId=resource_gate_held_id,reason="release workspace gate after resource timeout test")))+"\n");p.stdin.flush()
        resource_gate_status=call("dm_index_status")
        assert resource_gate_status["resourceStarts"]==0 and not resource_gate_status["resourceAlive"],resource_gate_status
        resource_after_gate=call("dm_get_map_info",file="type_move_transaction.dmm",limit=1)
        assert "error" not in resource_after_gate and resource_after_gate["tileCount"]==1,resource_after_gate
        after_resource_gate_status=call("dm_index_status")
        assert after_resource_gate_status["resourceStarts"]==1 and after_resource_gate_status["resourceAlive"],after_resource_gate_status
        print("Native navigation, reviewed rename, signature and type move application, multi-file recovery, fail-closed origin, real crash recovery, worker timeout/cancellation/shutdown, corrupted response/init recovery and single residency passed",flush=True)
    finally:
        if p.poll() is None:
            p.stdin.close()
            try:p.wait(timeout=10)
            except subprocess.TimeoutExpired:p.kill();p.wait(timeout=5)
