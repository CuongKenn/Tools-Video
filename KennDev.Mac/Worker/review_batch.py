"""One asynchronous script per project. Never resubmit an ambiguous creation."""
import base64
import json
import re
from uuid import uuid4

import requests
from review_store import read, write


class Rejected(RuntimeError):
    pass


def api(name, token, path, **kwargs):
    if not token or not token.isascii() or any(c.isspace() for c in token):
        raise Rejected("Kiểm tra khóa API.")
    if name == "openai":
        host = "api.openai.com"
        headers = {"Authorization": "Bearer " + token}
    elif name == "anthropic":
        host = "api.anthropic.com"
        headers = {"x-api-key": token, "anthropic-version": "2023-06-01"}
    else:
        raise ValueError("Dịch vụ API không hợp lệ.")
    response = requests.request("POST" if kwargs else "GET", f"https://{host}/v1/{path}",
                                headers=headers, timeout=(20, 300), allow_redirects=False, **kwargs)
    if response.status_code not in range(200, 300):
        error = Rejected if response.status_code in (400, 401, 403, 404, 413, 429) else RuntimeError
        raise error(f"{host} · HTTP {response.status_code}. Kiểm tra mô hình, khóa và hạn mức.")
    return response


def safe_id(value):
    if not isinstance(value, str) or not re.fullmatch(r"[\w-]+", value, re.ASCII):
        raise ValueError("Mã tác vụ không hợp lệ.")
    return value


def anthropic_schema(value):
    if isinstance(value, dict):
        return {k: anthropic_schema(v) for k, v in value.items()
                if k not in ("minItems", "maxItems", "minimum", "maximum")}
    return value


def create(name, token, model, prompt, spec, frames, label):
    openai = name == "openai"
    content = [{"type": "input_text" if openai else "text", "text": prompt}]
    for index, jpeg in frames():
        data = base64.b64encode(jpeg).decode()
        content.append({"type": "input_text" if openai else "text", "text": f"Ảnh slot {index}, lựa chọn 0"})
        content.append({"type": "input_image", "image_url": "data:image/jpeg;base64," + data} if openai else
                       {"type": "image", "source": {"type": "base64", "media_type": "image/jpeg", "data": data}})
    messages = [{"role": "user", "content": content}]
    if openai:
        fmt = {"type": "json_schema", "name": "movie_review", "strict": True, "schema": spec}
        row = {"custom_id": label, "method": "POST", "url": "/v1/responses",
               "body": {"model": model, "input": messages, "store": False, "text": {"format": fmt}}}
        file = ("review.jsonl", (json.dumps(row, ensure_ascii=False)+"\n").encode(), "application/jsonl")
        upload = api(name, token, "files", files={"file": file}, data={"purpose": "batch"}).json()
        return "batches", {"input_file_id": upload["id"], "endpoint": "/v1/responses", "completion_window": "24h",
                           "metadata": {"review": label}}
    fmt = {"type": "json_schema", "schema": anthropic_schema(spec)}
    params = {"model": model, "max_tokens": 64000, "messages": messages, "output_config": {"format": fmt}}
    return "messages/batches", {"requests": [{"custom_id": label, "params": params}]}


def extract(name, row):
    if name == "openai":
        body = (row.get("response") or {}).get("body", {})
        if body.get("status") == "completed":
            return json.loads("".join(p["text"] for item in body["output"] if item["type"] == "message"
                                      for p in item["content"] if p["type"] == "output_text"))
    elif row["result"]["type"] == "succeeded":
        message = row["result"]["message"]
        if message["stop_reason"] == "end_turn":
            return json.loads("".join(p["text"] for p in message["content"] if p["type"] == "text"))
    raise ValueError("Batch không trả kịch bản đầy đủ. Kiểm tra lỗi ở nhà cung cấp trước khi tăng phiên bản.")


def batch(project, name, req, prompt, spec, frames):
    ticket = project / "batch.json"
    token = req["apiKey"]
    if not ticket.exists():
        label = "review-" + uuid4().hex
        path, payload = create(name, token, req["writerModel"], prompt, spec, frames, label)
        write(ticket, {"label": label})
        try:
            result = api(name, token, path, json=payload).json()
        except Rejected:
            ticket.unlink()
            raise
        write(ticket, {"label": label, "id": safe_id(result["id"])})
        return None
    info = read(ticket)
    if not info.get("id"):
        raise ValueError("Mất xác nhận khi tạo Batch. Kiểm tra trên dịch vụ trước khi tăng phiên bản để tránh phí trùng.")
    identifier = safe_id(info["id"])
    if name == "openai":
        status = api(name, token, "batches/" + identifier).json()
        if status["status"] in ("cancelled", "expired", "failed"):
            raise ValueError("OpenAI Batch đã dừng. Kiểm tra tài khoản trước khi tăng phiên bản.")
        if status["status"] != "completed":
            return None
        if not status.get("output_file_id"):
            raise ValueError("OpenAI Batch không có kết quả. Hãy kiểm tra lỗi trong tài khoản API.")
        path = "files/" + safe_id(status["output_file_id"]) + "/content"
    else:
        path = "messages/batches/" + identifier
        if api(name, token, path).json()["processing_status"] != "ended":
            return None
        path += "/results"
    for line in api(name, token, path).content.splitlines():
        if line.strip():
            row = json.loads(line)
            if row["custom_id"] == info["label"]:
                return extract(name, row)
    raise ValueError("Không tìm thấy kết quả của phim trong Batch.")


def image(token, concept, jpeg):
    response = api("openai", token, "images/edits", files={"image": ("scene.jpg", jpeg, "image/jpeg")},
                   data={"model": "gpt-image-2.5-flare", "size": "1536x1024",
                         "prompt": "Landscape film thumbnail, keep subject inside central 16:9 crop, no text. " + concept})
    return base64.b64decode(response.json()["data"][0]["b64_json"], validate=True)
