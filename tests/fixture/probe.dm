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
    call(src, "helper")()
    return .()

/datum/dm_mcp_call_probe/proc/top_entry()
    entry()

/proc/dm_mcp_global_caller()
    ::dm_mcp_global_helper()
