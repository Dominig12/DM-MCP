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
