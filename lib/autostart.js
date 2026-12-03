'use strict';
/**
 * autostart.js — Bật/tắt/kiểm tra "khởi động cùng Windows" cho CHÍNH ứng dụng Zalo Sync.
 *
 * Dùng khóa Run của người dùng hiện tại:
 *   HKCU\Software\Microsoft\Windows\CurrentVersion\Run  (giá trị tên "ZaloSync")
 * → per-user, KHÔNG cần quyền admin, chạy ngay khi đăng nhập Windows. App được mở với cờ `--tray`
 * để khởi động thẳng xuống khay hệ thống (không bật cửa sổ), hợp với việc chạy nền.
 *
 * Đây là phần KHÁC với lịch đồng bộ hằng ngày (task_scheduler.js): autostart mở GIAO DIỆN app lúc
 * đăng nhập; task_scheduler chạy engine đồng bộ theo giờ dù không mở app.
 */
const { execFileSync } = require('child_process');

const RUN_KEY = 'HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Run';
const VALUE_NAME = 'ZaloSync';

/** Đường dẫn exe của app: ưu tiên biến ZALOSYNC_EXE (GUI truyền vào), nếu không có thử tham số. */
function resolveExe(explicit) {
  const exe = explicit || process.env.ZALOSYNC_EXE || '';
  return exe && exe.trim() ? exe.trim() : null;
}

/** Lệnh đăng ký trong Run key: "<exe>" --tray */
function runCommand(exe) {
  return `"${exe}" --tray`;
}

function reg(args) {
  return execFileSync('reg.exe', args, { encoding: 'utf8', windowsHide: true });
}

/** Trạng thái: {enabled, command?} — enabled=true nếu đã có giá trị ZaloSync trong Run key. */
function status() {
  try {
    const out = reg(['query', RUN_KEY, '/v', VALUE_NAME]);
    const m = out.match(/REG_SZ\s+(.+)\s*$/m);
    return { enabled: true, command: m ? m[1].trim() : null };
  } catch {
    return { enabled: false };
  }
}

/** Bật autostart: ghi "<exe>" --tray vào Run key. */
function enable(explicitExe) {
  const exe = resolveExe(explicitExe);
  if (!exe) return { ok: false, error: 'Không xác định được đường dẫn ZaloSync.exe (thiếu ZALOSYNC_EXE).' };
  try {
    reg(['add', RUN_KEY, '/v', VALUE_NAME, '/t', 'REG_SZ', '/d', runCommand(exe), '/f']);
    return { ok: true, enabled: true, command: runCommand(exe) };
  } catch (e) {
    return { ok: false, error: e.message };
  }
}

/** Tắt autostart: xóa giá trị khỏi Run key (không lỗi nếu vốn chưa có). */
function disable() {
  try {
    reg(['delete', RUN_KEY, '/v', VALUE_NAME, '/f']);
  } catch { /* chưa có → coi như đã tắt */ }
  return { ok: true, enabled: false };
}

module.exports = { status, enable, disable, RUN_KEY, VALUE_NAME };

if (require.main === module) {
  const cmd = process.argv[2];
  if (cmd === 'enable') console.log(JSON.stringify(enable(process.argv[3])));
  else if (cmd === 'disable') console.log(JSON.stringify(disable()));
  else console.log(JSON.stringify(status()));
}
