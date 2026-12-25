"""Gemini REST. Store the operation name before polling so the Mac can shut down."""
import base64
import http.client
import json
import re
import ssl
from urllib.parse import urlencode
from uuid import uuid4

from review_store import read, write
from review_script import prompt_for, schema, validate


class Rejected(RuntimeError):
    """A local validation error or a definitive HTTP rejection before job creation."""


def call(api_key, path, payload=None):
    import certifi
    if not re.fullmatch(r"[A-Za-z0-9._-]+", api_key):
        raise Rejected("Nhập khóa API Gemini hợp lệ.")
    data = json.dumps(payload, ensure_ascii=False).encode() if payload else None
    if data and len(data) >= 19_900_000:
        raise Rejected("Yêu cầu quá lớn. Hãy rút gọn phụ đề hoặc tắt gửi ảnh tham chiếu.")
    client = http.client.HTTPSConnection("generativelanguage.googleapis.com", timeout=180,
                                         context=ssl.create_default_context(cafile=certifi.where()))
    try:
        client.request("POST" if data else "GET", "/v1beta/" + path, data,
                       {"Content-Type": "application/json", "x-goog-api-key": api_key})
        response = client.getresponse()
        raw = response.read()
        if response.status >= 400:
            hints = {400: "Kiểm tra khóa, mô hình và cấu hình yêu cầu.", 403: "Kiểm tra quyền và thanh toán.",
                     404: "Kiểm tra tên mô hình hoặc mã Batch.", 429: "Đã hết hạn mức. Thử lại sau."}
            error = Rejected if response.status in (400, 401, 403, 404, 413, 429) else RuntimeError
            raise error(f"Gemini HTTP {response.status}. " + hints.get(response.status, "Hãy thử lại sau."))
        return json.loads(raw)
    finally:
        client.close()


def model_path(name, method):
    if not re.fullmatch(r"gemini-[A-Za-z0-9._-]+", name):
        raise ValueError("Tên mô hình Gemini không hợp lệ.")
    return f"models/{name}:{method}"


def request_body(slots, transcript, req, frames):
    parts = [{"text": prompt_for(slots, transcript, req)}]
    for index, jpeg in frames:
        parts += [{"text": f"Ảnh tham khảo slot {index}, lựa chọn 0."}, inline_image(jpeg)]
    return {"contents": [{"role": "user", "parts": parts}],
            "generationConfig": {"responseMimeType": "application/json", "responseJsonSchema": schema(len(slots))}}


def inline_image(jpeg):
    return {"inlineData": {"mimeType": "image/jpeg", "data": base64.b64encode(jpeg).decode("ascii")}}


def parts_of(response):
    candidates = response.get("candidates") or []
    if not candidates or candidates[0].get("finishReason", "STOP") != "STOP":
        raise ValueError("Gemini không trả kết quả đầy đủ. Kiểm tra nội dung hoặc giảm thời lượng.")
    return [p for p in candidates[0].get("content", {}).get("parts", []) if not p.get("thought")]


def result_of(operation):
    state = operation.get("metadata", {}).get("state", "")
    if operation.get("error") or state.endswith(("_FAILED", "_CANCELLED", "_EXPIRED")):
        raise RuntimeError(f"Tác vụ Gemini đã dừng ({state}). Chọn phiên bản kịch bản mới để gửi lại.")
    if not operation.get("done") and not state.endswith("_SUCCEEDED"):
        return None
    responses = operation.get("response", {}).get("inlinedResponses", {})
    if isinstance(responses, dict):
        responses = responses.get("inlinedResponses", [])
    if len(responses) != 1 or "response" not in responses[0]:
        raise ValueError("Gemini không trả về nội dung cho tác vụ này. Kiểm tra mô hình và hạn mức.")
    parts = parts_of(responses[0]["response"])
    return json.loads("".join(p.get("text", "") for p in parts))


def recover(api_key, label):
    path = "batches"
    while True:
        page = call(api_key, path)
        for operation in page.get("operations", []):
            if operation.get("metadata", {}).get("displayName") == label:
                return operation["name"]
        token = page.get("nextPageToken")
        if not token:
            raise ValueError("Chưa xác định Gemini đã nhận yêu cầu hay chưa. Hãy kiểm tra lại sau. "
                             "Ứng dụng sẽ không tự gửi trùng. Chỉ tăng phiên bản nếu cần gửi mới.")
        path = "batches?" + urlencode({"pageToken": token})


def batch(project, slots, transcript, req, frames, send):
    saved, ticket = project / "gemini.json", project / "batch.json"
    if saved.exists():
        return validate(read(saved), slots)
    if not ticket.exists():
        send(status="Gửi yêu cầu viết kịch bản và SEO tới Gemini")
        body = request_body(slots, transcript, req, frames())
        label = "KennDev-" + uuid4().hex
        payload = {"batch": {"display_name": label,
                             "input_config": {"requests": {"requests": [{"request": body}]}}}}
        endpoint = model_path(req["geminiModel"], "batchGenerateContent")
        write(ticket, {"label": label})
        try:
            operation = call(req["apiKey"], endpoint, payload)
        except Rejected:
            ticket.unlink(missing_ok=True)
            raise
        name = operation["name"]
        write(ticket, {"name": name})
    else:
        info = read(ticket)
        name = info.get("name")
        if not name:
            name = recover(req["apiKey"], info["label"])
            write(ticket, {"name": name})
        if not re.fullmatch(r"batches/[a-zA-Z0-9_-]+", name):
            raise ValueError("Mã Batch không hợp lệ.")
        operation = call(req["apiKey"], name)
    result = result_of(operation)
    if result is not None:
        write(saved, validate(result, slots))
    return result


def image(req, concept, jpeg):
    prompt = ("Create one editorial cinematic 16:9 YouTube thumbnail, no text or watermark. "
              "Use the supplied frame as visual reference. " + concept)
    payload = {"contents": [{"parts": [{"text": prompt}, inline_image(jpeg)]}],
               "generationConfig": {"responseModalities": ["TEXT", "IMAGE"], "imageConfig": {"aspectRatio": "16:9"}}}
    response = call(req["apiKey"], model_path(req["imageModel"], "generateContent"), payload)
    for part in parts_of(response):
        blob = part.get("inlineData")
        if blob and blob.get("mimeType", "").startswith("image/"):
            return base64.b64decode(blob["data"], validate=True)
    raise ValueError("Gemini chưa tạo được ảnh. Bản dựng và ảnh từ phim vẫn được giữ.")


def speech(api_key, voice, text, style):
    part = {"type": "text", "text": text,
            "annotations": [{"type": "speech_metadata", "style": f"Tiếng Việt, {style}, rõ ràng, tự nhiên"}]}
    payload = {"model": "gemini-3.8-flash-tts", "store": False,
               "input": [{"type": "user_input", "content": [part]}],
               "response_format": {"type": "audio"},
               "generation_config": {"speech_config": [{"voice": voice}]}}
    response = call(api_key, "interactions", payload)
    for step in reversed(response.get("steps", [])):
        if step.get("type") == "model_output":
            for item in step["content"]:
                if item.get("type") == "audio" and item.get("data"):
                    return base64.b64decode(item["data"], validate=True)
    raise ValueError("Gemini không trả về âm thanh. Kiểm tra hạn mức hoặc đổi giọng.")
