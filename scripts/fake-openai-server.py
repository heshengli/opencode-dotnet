#!/usr/bin/env python3
"""离线演示用的假 OpenAI 兼容服务端（仅用于验证 Agent 循环，不调用真实模型）。

用法:
    python scripts/fake-openai-server.py [port]

行为:
    1) 第一次请求（尚无 role=tool 消息）-> 返回一次 tool_call: read hello.txt
    2) 收到工具结果后 -> 返回最终文本，回显工具输出
    3) 若请求带 stream=true -> 以 SSE 分片返回同样内容，便于验证流式 Harness
"""
import json
import sys
from http.server import BaseHTTPRequestHandler, HTTPServer

PORT = int(sys.argv[1]) if len(sys.argv) > 1 else 8765


def split(text, size=4):
    return [text[i:i + size] for i in range(0, len(text), size)]


class Handler(BaseHTTPRequestHandler):
    def log_message(self, fmt, *args):
        pass

    def do_POST(self):
        length = int(self.headers.get("Content-Length", "0"))
        try:
            body = json.loads(self.rfile.read(length) or b"{}")
        except json.JSONDecodeError:
            body = {}
        messages = body.get("messages", [])
        tool_messages = [m for m in messages if m.get("role") == "tool"]

        if not tool_messages:
            response = {
                "choices": [{
                    "message": {
                        "role": "assistant",
                        "content": "我先读取 hello.txt。",
                        "tool_calls": [{
                            "id": "call_demo_1",
                            "type": "function",
                            "function": {
                                "name": "read",
                                "arguments": json.dumps({"path": "hello.txt"}),
                            },
                        }],
                    }
                }],
                "usage": {"prompt_tokens": 50, "completion_tokens": 12},
            }
        else:
            tool_text = tool_messages[-1].get("content", "")
            response = {
                "choices": [{
                    "message": {
                        "role": "assistant",
                        "content": "已完成读取。工具返回：\n" + tool_text,
                    }
                }],
                "usage": {"prompt_tokens": 120, "completion_tokens": 40},
            }

        if body.get("stream"):
            self._send_sse(response)
        else:
            self._send_json(response)

    def _send_json(self, response):
        data = json.dumps(response, ensure_ascii=False).encode("utf-8")
        self.send_response(200)
        self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    def _send_sse(self, response):
        self.send_response(200)
        self.send_header("Content-Type", "text/event-stream; charset=utf-8")
        self.send_header("Cache-Control", "no-cache")
        self.end_headers()

        message = response["choices"][0]["message"]
        content = message.get("content") or ""
        for piece in split(content):
            chunk = {"choices": [{"index": 0, "delta": {"content": piece}}]}
            self._write_sse(chunk)

        for index, call in enumerate(message.get("tool_calls") or []):
            function = call.get("function", {})
            name = function.get("name", "")
            arguments = function.get("arguments", "{}")
            self._write_sse({
                "choices": [{
                    "index": 0,
                    "delta": {
                        "tool_calls": [{
                            "index": index,
                            "id": call.get("id", f"call_{index}"),
                            "type": "function",
                            "function": {"name": name, "arguments": ""},
                        }]
                    },
                }]
            })
            for piece in split(arguments, 12):
                self._write_sse({
                    "choices": [{
                        "index": 0,
                        "delta": {
                            "tool_calls": [{
                                "index": index,
                                "function": {"arguments": piece},
                            }]
                        },
                    }]
                })

        self._write_sse({"usage": response.get("usage", {}), "choices": []})
        self.wfile.write(b"data: [DONE]\n\n")
        self.wfile.flush()

    def _write_sse(self, chunk):
        data = json.dumps(chunk, ensure_ascii=False)
        self.wfile.write(("data: " + data + "\n\n").encode("utf-8"))
        self.wfile.flush()


if __name__ == "__main__":
    print(f"fake OpenAI-compatible server listening on http://127.0.0.1:{PORT}/v1")
    HTTPServer(("127.0.0.1", PORT), Handler).serve_forever()
