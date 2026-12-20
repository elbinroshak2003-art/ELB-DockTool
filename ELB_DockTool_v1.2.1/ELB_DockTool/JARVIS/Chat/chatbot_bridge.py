#!/usr/bin/env python3
import argparse
import base64
import json
import sys
import traceback

try:
    sys.stdout.reconfigure(encoding="utf-8", errors="replace")
    sys.stderr.reconfigure(encoding="utf-8", errors="replace")
except Exception:
    pass


def eprint(*parts):
    print(*parts, file=sys.stderr, flush=True)


def b64_text(value: str) -> str:
    return base64.b64encode((value or "").encode("utf-8")).decode("ascii")


def decode_text(value: str) -> str:
    return base64.b64decode(value.encode("ascii")).decode("utf-8")


def emit(tag: str, payload: str = ""):
    print(tag if not payload else tag + ":" + b64_text(payload), flush=True)


def normalize_error(exc: Exception) -> str:
    text = str(exc).strip() or repr(exc)
    status = getattr(exc, "status_code", None)
    response = getattr(exc, "response", None)
    if status is None and response is not None:
        status = getattr(response, "status_code", None)
    if status == 429 or "429" in text or "rate limit" in text.lower():
        return "Gemini returned HTTP 429 (Too Many Requests). Check your Google AI Studio quota, request limits, or billing configuration. " + text
    if isinstance(exc, ModuleNotFoundError) and (getattr(exc, "name", "") or "").startswith("google"):
        return "The Google Gemini Python SDK is missing. Run JARVIS/Chat/install_chat.bat using the Python runtime configured in JARVIS Voice Setup."
    return text


def gemini_answer(question, conversation_context, api_key, model, grounding_context):
    try:
        from google import genai
        from google.genai import types
    except Exception as exc:
        raise RuntimeError(normalize_error(exc)) from exc

    if not api_key.strip():
        raise RuntimeError("Gemini API key is not configured. Open JARVIS > API USE and add your Gemini API key.")

    client = genai.Client(api_key=api_key.strip())

    def explain_elb_control(control_name: str) -> dict:
        """Returns verified live ELB-DockTool UI catalog grounding for a control or field question."""
        return {"control_name": control_name, "grounding_context": grounding_context}

    prompt = (
        "You are JARVIS Normal Task, a CADD/medicinal-chemistry research assistant. "
        "Answer clearly and concisely. Never operate ELB-DockTool. Never invent facts or citations. "
        "Use plain readable text and Unicode symbols where useful (for example, Å, ≈, ×, ±). "
        "Do not use LaTeX math delimiters or raw LaTeX commands.\n\n"
        "Conversation:\n" + (conversation_context or "") + "\n\nUser:\n" + question
    )
    config_kwargs = {}
    if grounding_context.strip():
        config_kwargs["tools"] = [explain_elb_control]

    response = client.models.generate_content(
        model=(model or "gemini-3.8-flash").strip() or "gemini-3.8-flash",
        contents=prompt,
        config=types.GenerateContentConfig(**config_kwargs),
    )
    answer = getattr(response, "text", None) or ""
    if answer.strip():
        return answer.strip()
    raise RuntimeError("Gemini returned no text output.")


def ask(payload):
    question = str(payload.get("question", "")).strip()
    conversation_context = str(payload.get("conversation_context", ""))
    gemini_key = str(payload.get("api_key_gemini", ""))
    gemini_model = str(payload.get("model_gemini", "gemini-3.8-flash"))
    grounding_context = str(payload.get("grounding_context", ""))

    if not question:
        raise RuntimeError("The Normal Task question is empty.")
    if not gemini_key.strip():
        raise RuntimeError("Gemini API key is not configured. Open JARVIS > API USE and add your Gemini API key.")
    try:
        return gemini_answer(question, conversation_context, gemini_key, gemini_model, grounding_context)
    except Exception as exc:
        raise RuntimeError("Gemini could not answer this request: " + normalize_error(exc)) from exc


def server():
    # Do not require unused SDKs at worker startup. The worker always reaches
    # CHAT_READY; a missing Gemini SDK is reported against the specific request.
    print("CHAT_READY", flush=True)
    for raw in sys.stdin:
        line = raw.strip()
        if not line:
            continue
        if line.upper() == "EXIT":
            return 0
        if not line.upper().startswith("ASK:"):
            continue
        try:
            payload = json.loads(decode_text(line[4:].strip()))
            answer = ask(payload)
            emit("CHAT_ANSWER", answer)
        except Exception as exc:
            detail = normalize_error(exc)
            eprint("CHAT_ERROR:", repr(exc))
            emit("CHAT_ERROR", detail)
    return 0


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("command", choices=["server"])
    args = parser.parse_args()
    if args.command == "server":
        return server()
    return 0


if __name__ == "__main__":
    try:
        sys.exit(main())
    except Exception:
        traceback.print_exc(file=sys.stderr)
        sys.exit(1)
