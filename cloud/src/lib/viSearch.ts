export function normalizeViSearch(input: string): string {
  return input
    .normalize('NFD')
    .replace(/[\u0300-\u036f]/g, '')
    .replace(/đ/g, 'd')
    .replace(/Đ/g, 'D')
    .toLowerCase()
    .replace(/[^\p{L}\p{N}\s]+/gu, ' ')
    .replace(/\s+/g, ' ')
    .trim();
}

export function buildFtsMatchQuery(rawQuery: string): string {
  const normalized = normalizeViSearch(rawQuery);
  if (!normalized) return '';
  const tokens = normalized
    .split(' ')
    .map((t) => t.trim())
    .filter((t) => t.length > 0 && /^[\p{L}\p{N}]+$/u.test(t));
  if (tokens.length === 0) return '';
  // Prefix match each token safely quoted for FTS5
  return tokens.map((t) => `"${t}"*`).join(' AND ');
}

export function extractVietnameseKeywords(text: string): string[] {
  const stopWords = new Set([
    'va', 'cua', 'la', 'cho', 'trong', 'voi', 'cac', 'nhung', 'mot', 'nay', 'kia',
    'thi', 'ma', 'khi', 'den', 'tu', 'se', 'da', 'dang', 'duoc', 'bi', 'khong',
    'chua', 'co', 'can', 'phai', 'nen', 've', 'ra', 'vao', 'len', 'xuong', 'qua',
    'lai', 'anh', 'chi', 'em', 'minh', 'toi', 'ban', 'ho', 'nhom', 'nhe', 'nha',
    'gui', 'lam', 'xem', 'neu', 'theo', 'truoc', 'sau', 'ngay', 'tuan', 'thang',
    'the', 'and', 'for', 'with', 'that', 'this', 'from', 'will', 'have',
  ]);
  return normalizeViSearch(text)
    .split(' ')
    .filter((w) => w.length >= 2 && !stopWords.has(w));
}
