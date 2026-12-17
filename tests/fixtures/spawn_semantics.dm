/proc/spawn_log(msg)
    world.log << "[world.time] [msg]"

/proc/spawn_case_order()
    spawn_log("ORDER:start")
    spawn(0)
        spawn_log("ORDER:spawn0")
    spawn_log("ORDER:after_spawn0")
    spawn(5)
        spawn_log("ORDER:spawn5")
    spawn_log("ORDER:after_spawn5")
    sleep(10)
    spawn_log("ORDER:after_sleep")

/proc/spawn_case_capture()
    var/x = 1
    spawn(0)
        spawn_log("CAPTURE:body_before x=[x]")
        x = 5
        spawn_log("CAPTURE:body_after x=[x]")
    spawn_log("CAPTURE:parent_before x=[x]")
    sleep(1)
    spawn_log("CAPTURE:parent_after x=[x]")

/proc/spawn_case_delay_expr()
    var/d = 0
    spawn(d)
        spawn_log("DELAY:body d=[d]")
    d = 7
    spawn_log("DELAY:parent_changed d=[d]")
    sleep(10)
    spawn_log("DELAY:after_sleep d=[d]")

/proc/spawn_case_return()
    spawn(0)
        spawn_log("RETURN:inside_before")
        return 42
        spawn_log("RETURN:inside_after")
    spawn_log("RETURN:parent_after")
    sleep(2)

/proc/spawn_case_nested()
    spawn(0)
        spawn_log("NESTED:outer_before")
        spawn(0)
            spawn_log("NESTED:inner")
        spawn_log("NESTED:outer_after")
    spawn_log("NESTED:parent_after")
    sleep(3)

/proc/spawn_case_throw_caught_inside()
    spawn(0)
        try
            spawn_log("THROW:inside_try")
            throw "spawn-error"
        catch(var/e)
            spawn_log("THROW:inside_catch e=[e]")
    spawn_log("THROW:parent_after")
    sleep(2)

/proc/spawn_case_throw_outside()
    try
        spawn(0)
            spawn_log("THROWOUT:spawn_before_throw")
            throw "escaped"
        spawn_log("THROWOUT:after_spawn_call")
    catch(var/e)
        spawn_log("THROWOUT:outer_catch e=[e]")
    sleep(2)
    spawn_log("THROWOUT:after_sleep")

/proc/spawn_case_sleep_parent()
    spawn(0)
        spawn_log("SLEEPP:spawn_start")
        sleep(3)
        spawn_log("SLEEPP:spawn_done")
    spawn_log("SLEEPP:parent_start")
    sleep(1)
    spawn_log("SLEEPP:parent_after_1")
    sleep(3)
    spawn_log("SLEEPP:parent_done")

/proc/spawn_case_try_throw_in_spawn_inside_try()
    try
        spawn(0)
            throw "inner"
        spawn_log("TRYSPAWN:try_continues")
    catch(var/e)
        spawn_log("TRYSPAWN:outer_catch e=[e]")
    sleep(2)

/var/global/spawn_delay_probe = 5

/proc/spawn_case_delay_global()
    spawn_log("DELAYG:before time=[world.time]")
    spawn(spawn_delay_probe)
        spawn_log("DELAYG:body time=[world.time]")
    spawn_delay_probe = 0
    spawn_log("DELAYG:parent_after_change time=[world.time]")

/proc/spawn_case_try_after()
    try
        spawn(0)
            spawn_log("TRYA:child_before_throw")
            throw "boom"
        spawn_log("TRYA:after_spawn_in_try")
    catch(var/e)
        spawn_log("TRYA:catch e=[e]")
    spawn_log("TRYA:after_try")
    sleep(2)
    spawn_log("TRYA:after_sleep")

/proc/spawn_case_capture_list()
    var/list/items = list(1)
    var/x = 1
    spawn(0)
        items += 2
        x = 9
        spawn_log("CAPLIST:child len=[items.len] x=[x]")
    x = 7
    spawn_log("CAPLIST:parent len=[items.len] x=[x]")
    sleep(2)
    spawn_log("CAPLIST:parent_after len=[items.len] x=[x]")

/var/global/spawn_test_flag = 0
/var/global/spawn_test_child_x = 0
/var/global/spawn_test_caught = "none"
/var/global/spawn_test_outer_caught = "none"
/var/global/list/spawn_test_items = list()

/proc/spawn_test_expect(name, actual, expected)
    if(actual != expected)
        CRASH("DM_MCP_SPAWN_FAILED [name]: [actual] != [expected]")
    return 1

/proc/spawn_semantics_verified()
    var/scalar = 1
    spawn_test_flag = 0
    spawn(0)
        spawn_test_flag = 1
    spawn_test_expect("parent continues before child", spawn_test_flag, 0)
    sleep(2)
    spawn_test_expect("spawn0 ran after yield", spawn_test_flag, 1)

    spawn_test_flag = 0
    spawn(10)
        spawn_test_flag = 2
    spawn_test_flag = 3
    sleep(2)
    spawn_test_expect("positive delay not immediate", spawn_test_flag, 3)
    sleep(10)
    spawn_test_expect("positive delay ran", spawn_test_flag, 2)

    var/local_delay = 10
    spawn_test_flag = 0
    spawn(local_delay)
        spawn_test_flag = 4
    local_delay = 0
    sleep(2)
    spawn_test_expect("captured delay expression", spawn_test_flag, 0)
    sleep(10)
    spawn_test_expect("captured delay fired later", spawn_test_flag, 4)

    spawn_test_items = list(1)
    spawn(0)
        spawn_test_child_x = scalar
        scalar = 5
        spawn_test_items += 2
    scalar = 7
    sleep(2)
    spawn_test_expect("captured scalar snapshot", spawn_test_child_x, 1)
    spawn_test_expect("parent scalar unchanged", scalar, 7)
    spawn_test_expect("shared list mutation", spawn_test_items.len, 2)

    spawn_test_flag = 0
    spawn(0)
        spawn_test_flag = 1
        return
        spawn_test_flag = 9
    sleep(2)
    spawn_test_expect("return exits spawned block", spawn_test_flag, 1)

    spawn_test_flag = 0
    spawn(0)
        spawn(0)
            spawn_test_flag = 6
        spawn_test_flag = 5
    sleep(2)
    spawn_test_expect("nested spawn ran", spawn_test_flag, 6)

    spawn_test_caught = "none"
    spawn(0)
        try
            throw "inside"
        catch(var/e)
            spawn_test_caught = e
    sleep(2)
    spawn_test_expect("child local try/catch", spawn_test_caught, "inside")

    spawn_test_outer_caught = "none"
    try
        spawn(0)
            throw "outside"
    catch(var/e)
        spawn_test_outer_caught = e
    sleep(2)
    spawn_test_expect("surrounding catch sees child throw", spawn_test_outer_caught, "outside")
    return 1
