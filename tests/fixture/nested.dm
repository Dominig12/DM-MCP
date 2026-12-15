/datum/dm_mcp_macro_probe
    var/first = DM_MCP_TEST_VALUE
    var/combined = DM_MCP_TEST_ADD(3)
#undef DM_MCP_TEST_VALUE
#define DM_MCP_TEST_VALUE 11
/datum/dm_mcp_macro_probe
    var/second = DM_MCP_TEST_VALUE
