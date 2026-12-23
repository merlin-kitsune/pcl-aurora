"""可选的官方 Python SDK 互操作测试。仅接收本轮隔离服务的配置，不写入客户端配置。"""
import asyncio
import json
import sys
from importlib.metadata import version

import httpx
from mcp import ClientSession
from mcp.client.streamable_http import streamable_http_client


async def run(config):
    assert config["url"].startswith("http://127.0.0.1:")
    async with httpx.AsyncClient(headers=config["headers"], trust_env=False, timeout=6) as http:
        async with streamable_http_client(config["url"], http_client=http) as (reader, writer, _):
            async with ClientSession(reader, writer) as session:
                server = await session.initialize()
                assert server.serverInfo.name == "pcl-aurora"
                assert len((await session.list_tools()).tools) == 34
                status = await session.call_tool("pcl_status", {})
                assert not status.isError and not status.structuredContent["actionsEnabled"]
                instances = await session.call_tool("pcl_list_instances", {"limit": 10})
                assert not instances.isError and len(instances.structuredContent["items"]) == 1
                print("MCP SDK", version("mcp"), server.protocolVersion)


asyncio.run(run(json.load(sys.stdin)["mcpServers"]["pcl-aurora"]))
