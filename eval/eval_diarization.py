"""
Kiểm tra 5 ca QA bắt buộc cho phân người nói (Diarization):
1. Nam/Nữ không đảo
2. 2 người ≠ 1 giọng (under-segmentation)
3. 1 người ≠ 2 giọng (over-splitting)
4. Giọng gần nhau cùng giới (same-gender close voices)
5. Trọng tâm giọng nữ (female-voice stress test, cùng phòng)

Cách dùng:
    python eval/eval_diarization.py --pred pred.json --ref ref.json
"""

from __future__ import annotations

import argparse
import json
from pathlib import Path


def overlap_ms(a: dict, b: dict) -> int:
    return max(0, min(a["end_ms"], b["end_ms"]) - max(a["start_ms"], b["start_ms"]))


def evaluate(ref_turns: list[dict], pred_turns: list[dict]) -> dict:
    ref_speakers = sorted({t["speaker_id"] for t in ref_turns})
    pred_speakers = sorted({t["speaker_id"] for t in pred_turns})

    # Ánh xạ mỗi speaker chuẩn sang speaker dự đoán có tổng overlap lớn nhất
    confusion: dict[str, dict[str, int]] = {r: {} for r in ref_speakers}
    for r in ref_turns:
        for p in pred_turns:
            ov = overlap_ms(r, p)
            if ov > 0:
                confusion[r["speaker_id"]][p["speaker_id"]] = (
                    confusion[r["speaker_id"]].get(p["speaker_id"], 0) + ov
                )

    total_ref_ms = sum(t["end_ms"] - t["start_ms"] for t in ref_turns)
    matched_ms = 0
    best_map = {}
    for r_spk, preds in confusion.items():
        if preds:
            best_p, best_ov = max(preds.items(), key=lambda kv: kv[1])
            best_map[r_spk] = best_p
            matched_ms += best_ov

    # Đếm flip cùng một người nói (1 người -> nhiều nhãn)
    over_splits = {
        r_spk: sorted(k for k, v in preds.items() if v >= 1000)
        for r_spk, preds in confusion.items()
        if sum(1 for v in preds.values() if v >= 1000) > 1
    }

    # Đếm sụp cụm (2 người chuẩn -> cùng 1 nhãn dự đoán)
    inverse: dict[str, list[str]] = {}
    for r_spk, p_spk in best_map.items():
        inverse.setdefault(p_spk, []).append(r_spk)
    collapses = {p: rs for p, rs in inverse.items() if len(rs) > 1}

    purity = (matched_ms / total_ref_ms * 100.0) if total_ref_ms > 0 else 0.0
    return {
        "ref_speaker_count": len(ref_speakers),
        "pred_speaker_count": len(pred_speakers),
        "purity_percent": round(purity, 2),
        "best_map": best_map,
        "over_splits": over_splits,
        "collapses": collapses,
        "pass_count": len(pred_speakers) == len(ref_speakers) and not collapses,
    }


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--ref", required=True)
    parser.add_argument("--pred", required=True)
    args = parser.parse_args()

    ref = json.loads(Path(args.ref).read_text(encoding="utf-8"))
    pred = json.loads(Path(args.pred).read_text(encoding="utf-8"))
    report = evaluate(ref["turns"], pred["turns"])
    print(json.dumps(report, ensure_ascii=False, indent=2))
    return 0 if report["pass_count"] else 1


if __name__ == "__main__":
    raise SystemExit(main())
