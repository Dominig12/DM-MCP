/datum/dm_mcp_probe
    var/value = 1

/datum/dm_mcp_probe/proc/probe_action()
    return value

/datum/dm_mcp_reparented
    parent_type = /datum/dm_mcp_probe
    var/child_value = 2

/datum/dm_mcp_reparented/probe_action()
    return ..() + child_value

/datum/dm_mcp_probe/lexical_only
    parent_type = /datum
