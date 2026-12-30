import assert from 'node:assert/strict';
import test from 'node:test';
import { buildFtsMatchQuery, normalizeViSearch } from './viSearch.ts';

test('normalizeViSearch removes Vietnamese tones and converts đ/Đ to d', () => {
  assert.equal(normalizeViSearch('Đường đi Việt Nam — Đã xong!'), 'duong di viet nam da xong');
  assert.equal(normalizeViSearch('MODULE Thanh Toán 17/01'), 'module thanh toan 17 01');
});

test('buildFtsMatchQuery formats safe prefix queries', () => {
  assert.equal(buildFtsMatchQuery('đường dẫn API'), '"duong"* AND "dan"* AND "api"*');
  assert.equal(buildFtsMatchQuery('   ***   '), '');
  assert.equal(buildFtsMatchQuery('minh "drop table"'), '"minh"* AND "drop"* AND "table"*');
});
