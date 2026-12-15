#define DM_MCP_TEST_VALUE 7
#define DM_MCP_TEST_ADD(x) ((x) + 1)
#include "nested.dm"
#if 0
#include "inactive.dm"
#endif
#undef DM_MCP_TEST_VALUE
#undef DM_MCP_TEST_ADD
