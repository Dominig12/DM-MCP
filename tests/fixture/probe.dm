/datum/dm_mcp_probe
    var/value = 1

/datum/dm_mcp_probe/proc/probe_action(amount = 1)
    return value + amount

/datum/dm_mcp_reparented
    parent_type = /datum/dm_mcp_probe
    var/child_value = 2

/datum/dm_mcp_reparented/probe_action(amount = 1)
    return ..() + child_value

/datum/dm_mcp_probe/lexical_only
    parent_type = /datum

/datum/dm_mcp_reparented/probe_action(amount = 2)
    return ..() + amount

/proc/dm_mcp_global_helper()
    return 3

/datum/dm_mcp_call_probe
    var/datum/dm_mcp_call_probe/other

/datum/dm_mcp_call_probe/proc/helper()
    return 1

/datum/dm_mcp_call_probe/proc/entry()
    if(helper())
        src.helper()
    ::dm_mcp_global_helper()
    other.helper()
    var/unknown = other
    unknown:helper()
    call(src, "helper")()
    return .()

/datum/dm_mcp_call_probe/proc/top_entry()
    entry()

/proc/dm_mcp_global_caller()
    ::dm_mcp_global_helper()


/datum/dm_mcp_receiver
    var/datum/dm_mcp_receiver/next_receiver

/datum/dm_mcp_receiver/proc/ping()
    return 1

/datum/dm_mcp_receiver/proc/get_receiver() as /datum/dm_mcp_receiver
    return src

/datum/dm_mcp_receiver_holder
    var/datum/dm_mcp_receiver/peer

/datum/dm_mcp_receiver_holder/child

/datum/dm_mcp_receiver_holder/child/proc/typed_calls(datum/dm_mcp_receiver/arg)
    arg.ping()
    var/datum/dm_mcp_receiver/local = arg
    local.ping()
    peer.ping()
    src.peer.next_receiver.ping()
    arg.get_receiver().ping()
    for(var/datum/dm_mcp_receiver/item in list(arg))
        item.ping()
    if(arg)
        var/peer = arg
        peer:ping()
    peer.ping()
    arg:ping()
    var/untyped = arg
    untyped:ping()


var/const/dm_mcp_global_mask = (1 << 4) | 3

/datum/dm_mcp_values
    var/const/mask = (1 << 3) | 2
    var/amount = 4
    var/list/values = list("alpha" = 2, "beta", null)
    var/datum/dm_mcp_receiver/object = new /datum/dm_mcp_receiver

/datum/dm_mcp_values/child
    amount = 8
    values = list("alpha" = 2, /datum/dm_mcp_receiver = /datum/dm_mcp_probe, "beta", null)

/datum/dm_mcp_values/low
    amount = 2
    values = list("other" = 7, "/datum/dm_mcp_receiver")

/datum/dm_mcp_values/inherited

/datum/dm_mcp_values/text_value
    amount = "eight"


/datum/dm_mcp_dispatch_base/proc/dispatch_ping()
    return 1

/datum/dm_mcp_dispatch_base/child/dispatch_ping()
    return ..() + 1

/datum/dm_mcp_dispatch_base/child/leaf

/datum/dm_mcp_dispatch_reparented
    parent_type = /datum/dm_mcp_dispatch_base

/datum/dm_mcp_dispatch_reparented/dispatch_ping()
    return 3

/datum/dm_mcp_dispatch_base/lexical_only
    parent_type = /datum

/datum/dm_mcp_dispatch_base/lexical_only/proc/dispatch_ping()
    return 4

/proc/dm_mcp_dispatch_call(datum/dm_mcp_dispatch_base/receiver)
    return receiver.dispatch_ping()

/proc/dm_mcp_dispatch_top(datum/dm_mcp_dispatch_base/receiver)
    return dm_mcp_dispatch_call(receiver)


/proc/dm_mcp_rename_target()
    return 17

/proc/dm_mcp_rename_collision()
    return 23

/proc/dm_mcp_rename_probe()
    dm_mcp_rename_target()
    dm_mcp_rename_target()
    var/text = "dm_mcp_rename_target"
    return text


/obj/dm_mcp_map_probe
    icon = 'probe.dmi'

/obj/dm_mcp_map_probe/child
    var/list/resource_list = list('probe.dmi', 'probe.dmi')

/proc/dm_mcp_resource_probe()
    return 'probe.dmi'
