"""
Đo WER tiếng Việt/Anh sau chuẩn hóa (chữ thường, bỏ dấu câu, quy đổi số cơ bản).
Chỉ bật bản kết hợp (ensemble) nếu WER của bản kết hợp < WER của engine đơn tốt nhất.

Cách dùng:
    python eval/eval_wer.py --manifest eval/manifest.json
"""

from __future__ import annotations

import argparse
import json
import re
import sys
import unicodedata
from pathlib import Path

DIGITS_VI = {
    "0": "khong",
    "1": "mot",
    "2": "hai",
    "3": "ba",
    "4": "bon",
    "5": "nam",
    "6": "sau",
    "7": "bay",
    "8": "tam",
    "9": "chin",
}


def normalize_for_wer(text: str, strip_accents: bool = False) -> list[str]:
    text = text.lower()
    # Chuẩn hóa số ngày tháng cơ bản (vd: 17/01 -> 17 01) và bỏ dấu câu
    text = re.sub(r"[/\-.,!?;:\"'()\[\]{}…—–]", " ", text)
    if strip_accents:
        text = unicodedata.normalize("NFD", text)
        text = "".join(ch for ch in text if unicodedata.combining(ch) == 0)
        text = text.replace("đ", "d")
    tokens = []
    for tok in text.split():
        # Giữ nguyên số nguyên để nhất quán giữa các engine, chuyển chữ số đơn 0-9 nếu cần
        if len(tok) == 1 and tok in DIGITS_VI and strip_accents:
            tokens.append(DIGITS_VI[tok])
        else:
            tokens.append(tok)
    return tokens


def levenshtein_ops(ref: list[str], hyp: list[str]) -> tuple[int, int, int, int]:
    """Trả về (substitutions, deletions, insertions, ref_len)."""
    n, m = len(ref), len(hyp)
    dp = [[(0, 0, 0, 0) for _ in range(m + 1)] for _ in range(n + 1)]
    for i in range(1, n + 1):
        dp[i][0] = (i, 0, i, 0)
    for j in range(1, m + 1):
        dp[0][j] = (j, 0, 0, j)
    for i in range(1, n + 1):
        for j in range(1, m + 1):
            if ref[i - 1] == hyp[j - 1]:
                dp[i][j] = dp[i - 1][j - 1]
            else:
                sub = dp[i - 1][j - 1]
                dele = dp[i - 1][j]
                ins = dp[i][j - 1]
                best = min(
                    (sub[0] + 1, sub[1] + 1, sub[2], sub[3]),
                    (dele[0] + 1, dele[1], dele[2] + 1, dele[3]),
                    (ins[0] + 1, ins[1], ins[2], ins[3] + 1),
                    key=lambda x: x[0],
                )
                dp[i][j] = best
    _, s, d, ins = dp[n][m]
    return s, d, ins, n


def main() -> int:
    parser = argparse.ArgumentParser(description="Tính WER từng engine và bản kết hợp")
    parser.add_argument("--manifest", required=True, help="File JSON danh sách mẫu đối chiếu")
    args = parser.parse_args()

    manifest_path = Path(args.manifest)
    if not manifest_path.exists():
        print(f"Không tìm thấy manifest: {manifest_path}", file=sys.stderr)
        return 1

    data = json.loads(manifest_path.read_text(encoding="utf-8"))
    clips = data.get("clips", [])
    if not clips:
        print("Manifest chưa có mẫu nào.", file=sys.stderr)
        return 1

    totals: dict[str, list[int]] = {}  # engine -> [S, D, I, N]
    for clip in clips:
        ref_tokens = normalize_for_wer(clip["reference_text"])
        for engine_name, hyp_text in clip["hypotheses"].items():
            hyp_tokens = normalize_for_wer(hyp_text)
            s, d, ins, n = levenshtein_ops(ref_tokens, hyp_tokens)
            acc = totals.setdefault(engine_name, [0, 0, 0, 0])
            acc[0] += s
            acc[1] += d
            acc[2] += ins
            acc[3] += n

    print("| Engine | WER (%) | Thay (S) | Xóa (D) | Chèn (I) | Tổng từ chuẩn |")
    print("|---|---:|---:|---:|---:|---:|")
    best_single = None
    ensemble_wer = None
    for engine, (s, d, ins, n) in sorted(totals.items()):
        wer = ((s + d + ins) / n * 100.0) if n > 0 else 0.0
        print(f"| {engine} | {wer:.2f}% | {s} | {d} | {ins} | {n} |")
        if engine.lower() in ("ensemble", "combined"):
            ensemble_wer = wer
        elif best_single is None or wer < best_single[1]:
            best_single = (engine, wer)

    if ensemble_wer is not None and best_single is not None:
        if ensemble_wer < best_single[1]:
            print(f"\nKết luận: NÊN DÙNG bản kết hợp ({ensemble_wer:.2f}% < {best_single[0]} {best_single[1]:.2f}%).")
        else:
            print(
                f"\nKết luận: KHÔNG dùng bản kết hợp ({ensemble_wer:.2f}% >= {best_single[0]} {best_single[1]:.2f}%)."
            )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
