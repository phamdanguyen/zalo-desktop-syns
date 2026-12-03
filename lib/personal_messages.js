'use strict';
/**
 * personal_messages.js — Liệt kê & xuất tin nhắn HỘI THOẠI CÁ NHÂN (1-1) của chính người dùng.
 *
 * CHỈ ĐỌC: giải mã bản chụp tạm của Index.db và của từng Message/<convId>.db (SQLCipher v4), KHÔNG
 * ghi gì vào kho Zalo. Tin nhắn cá nhân khác nhóm ở chỗ conversation.isGroup = 0 và file DB là
 * "<userId>.db" (không có tiền tố 'g'). Giải nhiễu nội dung bằng XOR tuần hoàn theo UIN (mirror engine).
 */
const fs = require('fs');
const path = require('path');
const os = require('os');
const { DatabaseSync } = require('node:sqlite');
const { engineFile } = require('./engine_path');
const { decryptSqlcipherWithWal } = require('./group_discover');

const { snapshotDbWithWal } = require(engineFile('lib_snapshot'));

/** Bỏ dấu tiếng Việt + thường hóa — để tìm kiếm không phân biệt dấu/hoa thường. */
function fold(str) {
  return (str || '').normalize('NFD').replace(/[̀-ͯ]/g, '')
    .replace(/đ/g, 'd').replace(/Đ/g, 'D').toLowerCase();
}

/** Giải nhiễu cột `message` (XOR tuần hoàn theo code unit với UIN). Mirror decodeXor của engine. */
function makeDecoder(key) {
  const KEY_CODES = Array.from(String(key), (c) => c.charCodeAt(0));
  const KEY_LEN = KEY_CODES.length || 32;
  function xor(raw) {
    const units = [];
    for (let i = 0; i < raw.length; i++) units.push(String.fromCharCode(raw.charCodeAt(i) ^ KEY_CODES[i % KEY_LEN]));
    const dec = units.join('').replace(/^"|"$/g, '');
    try { return JSON.parse(dec); } catch { return dec; }
  }
  return function decodeXor(str) {
    if (!str || str === '""') return '';
    try {
      const raw = JSON.parse(str);
      if (typeof raw !== 'string') return raw;
      return xor(raw);
    } catch {
      return xor(str);
    }
  };
}

/** Lấy chuỗi văn bản hiển thị từ kết quả decodeXor (chuỗi hoặc object). */
function textOf(decoded) {
  if (typeof decoded === 'string') return decoded;
  if (decoded && typeof decoded === 'object') return decoded.title || decoded.description || decoded.message || '';
  return '';
}

function openDecryptedIndex(zaloDataDir, key, tmp) {
  const idxSrc = path.join(zaloDataDir, 'Index.db');
  if (!fs.existsSync(idxSrc)) throw new Error(`Không thấy Index.db tại ${idxSrc}`);
  const enc = path.join(tmp, 'Index.enc.db');
  const dec = path.join(tmp, 'Index.dec.sqlite');
  snapshotDbWithWal(idxSrc, enc);
  if (!decryptSqlcipherWithWal(enc, dec, key)) throw new Error('Giải mã Index.db thất bại.');
  return new DatabaseSync(dec, { readOnly: true });
}

/**
 * Liệt kê các hội thoại cá nhân (1-1).
 * @param {{zaloDataDir:string, key:string}} opt
 * @returns {{ok:boolean, error?:string, conversations?:Array}}
 */
function discoverPersonal(opt) {
  const { zaloDataDir, key } = opt;
  if (!zaloDataDir || !key) return { ok: false, error: 'Thiếu zaloDataDir hoặc key.' };
  const tmp = fs.mkdtempSync(path.join(os.tmpdir(), 'zalosync_personal_'));
  try {
    let db;
    try { db = openDecryptedIndex(zaloDataDir, key, tmp); }
    catch (e) { return { ok: false, error: e.message }; }

    // bản đồ userId -> {name, phone} từ friend + friends_info
    const info = new Map();
    for (const tbl of ['friends_info', 'friend']) {
      try {
        for (const r of db.prepare(`SELECT userId, displayName, zaloName, phoneNumber FROM "${tbl}"`).all()) {
          const id = String(r.userId);
          if (!info.has(id)) info.set(id, { name: r.displayName || r.zaloName || '', phone: r.phoneNumber || '' });
        }
      } catch { /* bảng có thể thiếu ở phiên bản khác */ }
    }

    // mtime các Message DB cá nhân (không tiền tố 'g')
    const msgDir = path.join(zaloDataDir, 'Message');
    const onDisk = {};
    try {
      for (const f of fs.readdirSync(msgDir)) {
        const m = f.match(/^(\d+)\.db$/); // chỉ số thuần = cá nhân
        if (m) onDisk[m[1]] = fs.statSync(path.join(msgDir, f)).mtimeMs;
      }
    } catch { /* ignore */ }

    let rows = [];
    try { rows = db.prepare('SELECT userId, numMsg, pinned FROM conversation WHERE isGroup = 0').all(); }
    catch (e) { db.close(); return { ok: false, error: `Không đọc được bảng conversation: ${e.message}` }; }

    const conversations = rows.map((c) => {
      const id = String(c.userId);
      const meta = info.get(id) || {};
      const mtime = onDisk[id] || 0;
      return {
        id,
        name: meta.name || `UID ${id}`,
        phone: meta.phone || '',
        numMsg: c.numMsg || 0,
        pinned: !!c.pinned,
        hasDb: !!onDisk[id],
        lastActivity: mtime ? new Date(mtime).toISOString() : null,
        lastActivityMs: mtime,
      };
    }).sort((a, b) => b.lastActivityMs - a.lastActivityMs);

    db.close();
    return { ok: true, conversations };
  } catch (e) {
    return { ok: false, error: e.message };
  } finally {
    try { fs.rmSync(tmp, { recursive: true, force: true }); } catch {}
  }
}

/**
 * Xuất (và lọc theo từ khóa) tin nhắn của MỘT hội thoại cá nhân.
 * @param {{zaloDataDir:string, key:string, convId:string, search?:string, ownUid?:string, outFile?:string, limit?:number}} opt
 * @returns {{ok:boolean, error?:string, convId?:string, total?:number, matched?:number, file?:string, messages?:Array}}
 */
function exportPersonal(opt) {
  const { zaloDataDir, key, convId } = opt;
  if (!zaloDataDir || !key || !convId) return { ok: false, error: 'Thiếu zaloDataDir/key/convId.' };
  const dbSrc = path.join(zaloDataDir, 'Message', `${String(convId).replace(/^g/, '')}.db`);
  if (!fs.existsSync(dbSrc)) return { ok: false, error: `Chưa có dữ liệu hội thoại này trên máy (${dbSrc}). Hãy mở hội thoại trong Zalo để tải về.` };

  const tmp = fs.mkdtempSync(path.join(os.tmpdir(), 'zalosync_pexport_'));
  try {
    const enc = path.join(tmp, 'm.enc.db');
    const dec = path.join(tmp, 'm.dec.sqlite');
    snapshotDbWithWal(dbSrc, enc);
    if (!decryptSqlcipherWithWal(enc, dec, key)) return { ok: false, error: 'Giải mã DB hội thoại thất bại.' };
    let db;
    try { db = new DatabaseSync(dec, { readOnly: true }); }
    catch { return { ok: false, error: 'Khóa không đúng hoặc DB hỏng (không mở được SQLite).' }; }

    const decode = makeDecoder(key);
    const own = String(opt.ownUid || '0');
    let rows;
    try { rows = db.prepare('SELECT msgId, sendDttm, fromUid, dName, message, msgType FROM message ORDER BY sendDttm ASC').all(); }
    catch (e) { db.close(); return { ok: false, error: `Không đọc được bảng message: ${e.message}` }; }

    const needle = opt.search ? fold(String(opt.search)) : null;
    const limit = Number(opt.limit) > 0 ? Number(opt.limit) : 0;
    const messages = [];
    let total = 0;
    for (const r of rows) {
      total++;
      const decoded = decode(r.message);
      const text = textOf(decoded);
      if (needle && !fold(text).includes(needle)) continue;
      const ts = Number(r.sendDttm);
      const fromUid = String(r.fromUid);
      const sender = (fromUid === own || fromUid === '0') ? 'Tôi' : (r.dName || opt.peerName || `UID ${fromUid}`);
      messages.push({
        msgId: String(r.msgId),
        ts,
        date: ts ? new Date(ts).toISOString() : null,
        fromUid,
        sender,
        msgType: r.msgType,
        text,
      });
      if (limit && messages.length >= limit) break;
    }
    db.close();

    let file = null;
    if (opt.outFile) {
      fs.mkdirSync(path.dirname(opt.outFile), { recursive: true });
      const body = messages.map((m) => JSON.stringify(m)).join('\n') + (messages.length ? '\n' : '');
      fs.writeFileSync(opt.outFile, body, 'utf8');
      file = opt.outFile;
    }
    return { ok: true, convId: String(convId), total, matched: messages.length, file, messages: opt.outFile ? undefined : messages };
  } catch (e) {
    return { ok: false, error: e.message };
  } finally {
    try { fs.rmSync(tmp, { recursive: true, force: true }); } catch {}
  }
}

module.exports = { discoverPersonal, exportPersonal };

if (require.main === module) {
  const [, , cmd, dir, key, arg4, arg5] = process.argv;
  if (cmd === 'list') console.log(JSON.stringify(discoverPersonal({ zaloDataDir: dir, key }), null, 2));
  else if (cmd === 'export') console.log(JSON.stringify(exportPersonal({ zaloDataDir: dir, key, convId: arg4, search: arg5 }), null, 2));
  else console.log('usage: node personal_messages.js list|export <coreDir> <key> [convId] [search]');
}
