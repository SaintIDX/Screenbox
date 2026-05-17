#!/usr/bin/env python3
"""
ScreenBox v0.4 – näyttökaappaustyökalu
  Space     = kaappaa
  Ctrl+S    = pikavienti
  F         = freeze / unfreeze
  Esc       = piilota (system tray)
"""

import sys, os, io, json, tempfile, ctypes, re
from datetime import datetime

from PyQt5.QtWidgets import (
    QApplication, QWidget, QLabel, QPushButton, QHBoxLayout, QVBoxLayout,
    QFrame, QSpinBox, QComboBox, QLineEdit, QFileDialog, QMessageBox,
    QSlider, QSystemTrayIcon, QMenu, QAction
)
from PyQt5.QtCore import Qt, QRect, QByteArray, QBuffer, pyqtSignal, QTimer, QMimeData, QUrl
from PyQt5.QtGui import QPainter, QColor, QPen, QFont, QPalette, QPixmap, QIcon, QDrag

# ── Optionaaliset kirjastot ──────────────────────────────────────────────────
try:
    from reportlab.pdfgen import canvas as rl_canvas
    from reportlab.lib.utils import ImageReader
    from PIL import Image as PilImage
    HAS_PDF = True
except ImportError:
    HAS_PDF = False

try:
    from pypdf import PdfWriter, PdfReader
    HAS_PYPDF = True
except ImportError:
    HAS_PYPDF = False

try:
    import pytesseract
    HAS_OCR = True
except ImportError:
    HAS_OCR = False

try:
    import win32gui, win32api, win32con
    HAS_WIN32 = True
except ImportError:
    HAS_WIN32 = False

# ── Vakiot ───────────────────────────────────────────────────────────────────
TOOLBAR_H     = 36
MIN_W         = 240
MIN_AH        = 100
CAPTURE_DELAY = 80
DEFAULT_W     = 520
DEFAULT_H     = TOOLBAR_H + 340
COMPACT_W     = 420

C_BG     = QColor(20,  22,  38,  250)
C_BORDER = QColor(66,  133, 244, 200)
C_FREEZE = QColor(244, 164,   0, 200)
C_OVERLAY= QColor(40,  100, 255,  22)
C_ACCENT = QColor(66,  133, 244)

SETTINGS_PATH = os.path.join(os.path.expanduser("~"), ".screenbox_settings.json")
RECENTS_PATH  = os.path.join(os.path.expanduser("~"), ".screenbox_recents.json")
MAX_RECENTS   = 5


# ── Secure delete ────────────────────────────────────────────────────────────
def secure_delete(path: str):
    try:
        sz = os.path.getsize(path)
        with open(path, "wb") as f:
            f.write(b"\x00" * sz)
        os.unlink(path)
    except OSError:
        pass


# ── Puskuri ──────────────────────────────────────────────────────────────────
class CaptureBuffer:
    def __init__(self):
        self.items = []

    def add(self, pixmap, w, h, fmt="PNG", quality=90):
        ba  = QByteArray()
        buf = QBuffer(ba)
        buf.open(QBuffer.WriteOnly)
        qt_fmt = "JPEG" if fmt == "JPEG" else ("WEBP" if fmt == "WebP" else "PNG")
        pixmap.save(buf, qt_fmt, quality if qt_fmt != "PNG" else -1)
        buf.close()
        self.items.append({
            "pixmap": pixmap, "data": ba, "bytes": len(ba),
            "fmt": qt_fmt, "w": w, "h": h, "time": datetime.now(),
        })

    def remove(self, i):
        if 0 <= i < len(self.items): self.items.pop(i)

    def clear(self): self.items.clear()

    def total_mb(self):
        return sum(i["bytes"] for i in self.items) / 1024 / 1024

    def __len__(self): return len(self.items)


# ── Resize handle ────────────────────────────────────────────────────────────
class ResizeHandle(QWidget):
    CURSORS = {
        "nw": Qt.SizeFDiagCursor, "n": Qt.SizeVerCursor,  "ne": Qt.SizeBDiagCursor,
        "e":  Qt.SizeHorCursor,   "se": Qt.SizeFDiagCursor,"s":  Qt.SizeVerCursor,
        "sw": Qt.SizeBDiagCursor, "w":  Qt.SizeHorCursor,
    }
    CORNER = 14   # corner handle size px
    EDGE   = 8    # edge strip thickness px

    def __init__(self, direction, parent):
        super().__init__(parent)
        self.direction = direction
        self.setCursor(self.CURSORS[direction])
        self._start = self._orig = None

    def paintEvent(self, _):
        if len(self.direction) != 2:   # only draw on corners
            return
        p = QPainter(self)
        p.setRenderHint(QPainter.Antialiasing)
        win = self.window()
        color = C_FREEZE if (hasattr(win, "_frozen") and win._frozen) else C_ACCENT
        p.setBrush(color); p.setPen(QPen(QColor(255,255,255,160), 1.5))
        p.drawRoundedRect(1, 1, self.width()-2, self.height()-2, 2, 2)

    def mousePressEvent(self, e):
        if e.button() == Qt.LeftButton and not getattr(self.window(), "_frozen", False):
            self._start = e.globalPos()
            self._orig  = self.window().geometry()

    def mouseMoveEvent(self, e):
        if not self._start: return
        dx = e.globalPos().x() - self._start.x()
        dy = e.globalPos().y() - self._start.y()
        g  = QRect(self._orig)
        if "e" in self.direction: g.setRight(max(g.left()+MIN_W,            g.right()+dx))
        if "s" in self.direction: g.setBottom(max(g.top()+MIN_AH+TOOLBAR_H, g.bottom()+dy))
        if "w" in self.direction: g.setLeft(min(g.right()-MIN_W,            g.left()+dx))
        if "n" in self.direction: g.setTop(min(g.bottom()-MIN_AH-TOOLBAR_H, g.top()+dy))
        self.window().setGeometry(g)

    def mouseReleaseEvent(self, _): self._start = None


# ── Dots ─────────────────────────────────────────────────────────────────────
class DotsWidget(QWidget):
    def __init__(self):
        super().__init__()
        self._n = self._max = 0; self._pct = 0.0
        self.setFixedHeight(TOOLBAR_H); self.setFixedWidth(2)

    def set(self, n, mx, pct):
        self._n, self._max, self._pct = n, mx, pct
        self.setFixedWidth(max(2, mx * 9 + 2)); self.update()

    def paintEvent(self, _):
        p = QPainter(self); p.setRenderHint(QPainter.Antialiasing)
        sz, gap, y = 6, 9, (self.height()-6)//2
        for i in range(self._max):
            c = (QColor("#ea4335") if self._pct>=1 else
                 QColor("#f4a400")  if self._pct>=.75 else
                 QColor("#4285f4")) if i < self._n else QColor(46,50,80)
            p.setBrush(c); p.setPen(Qt.NoPen)
            p.drawEllipse(i*gap, y, sz, sz)


# ── Toggle switch ─────────────────────────────────────────────────────────────
class ToggleSwitch(QWidget):
    toggled = pyqtSignal(bool)
    W, H = 36, 20

    def __init__(self, checked=False, parent=None):
        super().__init__(parent)
        self.setFixedSize(self.W, self.H)
        self._checked = checked
        self._x = self.H - 4 if checked else 4
        self.setCursor(Qt.PointingHandCursor)
        self._anim = QTimer(self); self._anim.setInterval(12)
        self._anim.timeout.connect(self._step)

    def is_checked(self): return self._checked

    def set_checked(self, val, emit=True):
        if val == self._checked: return
        self._checked = val; self._anim.start()
        if emit: self.toggled.emit(val)

    def mousePressEvent(self, _):
        if self.isEnabled(): self.set_checked(not self._checked)

    def changeEvent(self, e): super().changeEvent(e); self.update()

    def _step(self):
        target = self.W - self.H + 4 if self._checked else 4
        diff = target - self._x
        if abs(diff) <= 2: self._x = target; self._anim.stop()
        else: self._x += diff * 0.35
        self.update()

    def paintEvent(self, _):
        p = QPainter(self); p.setRenderHint(QPainter.Antialiasing)
        en = self.isEnabled()
        if   not en:          tc, kc = QColor(32,35,55),         QColor(70,75,100,160)
        elif self._checked:   tc, kc = QColor(66,133,244,200),   QColor(255,255,255,230)
        else:                 tc, kc = QColor(42,46,74),          QColor(255,255,255,230)
        p.setBrush(tc); p.setPen(Qt.NoPen)
        p.drawRoundedRect(0, 0, self.W, self.H, 10, 10)
        p.setBrush(kc)
        p.drawEllipse(int(self._x), (self.H-14)//2, 14, 14)


# ── Toolbar ───────────────────────────────────────────────────────────────────
class Toolbar(QWidget):
    sig_capture  = pyqtSignal()
    sig_settings = pyqtSignal()
    sig_export   = pyqtSignal()
    sig_import   = pyqtSignal()
    sig_counter  = pyqtSignal()
    sig_reset    = pyqtSignal()
    sig_freeze   = pyqtSignal()
    sig_panic    = pyqtSignal()
    sig_preset     = pyqtSignal(int)
    sig_autosnap   = pyqtSignal()
    sig_reset_size = pyqtSignal()
    sig_interval   = pyqtSignal()

    def __init__(self, parent=None):
        super().__init__(parent)
        self.setFixedHeight(TOOLBAR_H)
        self._drag_pos = None; self._frozen = False
        self._build()

    def _build(self):
        lay = QHBoxLayout(self)
        lay.setContentsMargins(5, 0, 6, 0); lay.setSpacing(4)

        grip = QLabel("⠿")
        grip.setStyleSheet("color:#3a3e60;font-size:16px;")
        grip.setCursor(Qt.SizeAllCursor); lay.addWidget(grip)
        lay.addWidget(self._sep())

        self.btn_cap = self._btn("📸  Kaappaa", primary=True)
        self.btn_cap.clicked.connect(self.sig_capture); lay.addWidget(self.btn_cap)

        lay.addWidget(self._sep())

        self.counter_lbl = QPushButton("0/8")
        self.counter_lbl.setStyleSheet("""
            QPushButton{background:none;border:none;color:#7ab3ff;
            font-weight:700;font-size:12px;padding:2px 5px;border-radius:4px;}
            QPushButton:hover{background:rgba(255,255,255,12);}""")
        self.counter_lbl.setCursor(Qt.PointingHandCursor)
        self.counter_lbl.clicked.connect(self.sig_counter)
        lay.addWidget(self.counter_lbl)

        self.btn_import = self._btn("⬆")
        self.btn_import.setToolTip("Tuo kuvia puskuriin")
        self.btn_import.clicked.connect(self.sig_import)
        lay.addWidget(self.btn_import)

        lay.addStretch()

        self.btn_menu = self._btn("☰")
        self.btn_menu.setToolTip("Valikko")
        self.btn_menu.clicked.connect(self._show_menu)
        lay.addWidget(self.btn_menu)

        # Off-layout — state tracked, referenced in menu
        self._interval_active = False
        self.btn_pa       = self._preset_btn("A"); self.btn_pa.setToolTip("Preset A")
        self.btn_pa.clicked.connect(lambda: self.sig_preset.emit(0))
        self.btn_pb       = self._preset_btn("B"); self.btn_pb.setToolTip("Preset B")
        self.btn_pb.clicked.connect(lambda: self.sig_preset.emit(1))
        self.btn_freeze   = self._btn("🔒"); self.btn_freeze.setCheckable(True)
        self.btn_reset_size = self._btn("⊡")
        self.btn_autosnap = self._btn("🎯"); self.btn_autosnap.setEnabled(HAS_WIN32)
        self.btn_settings = self._btn("⚙"); self.btn_settings.setCheckable(True)
        self.btn_export   = self._btn("⬇"); self.btn_export.setEnabled(False)
        self.btn_reset    = self._btn("⟳"); self.btn_reset.setEnabled(False)

    def _btn(self, text, primary=False, close=False, reset=False, panic=False):
        b = QPushButton(text)
        if primary:
            b.setStyleSheet("""QPushButton{background:rgba(30,160,80,55);
                border:1px solid rgba(60,200,100,55);color:#5de89a;
                padding:2px 10px;border-radius:4px;font-size:12px;font-weight:700;}
                QPushButton:hover{background:rgba(30,160,80,100);}
                QPushButton:disabled{color:#445;border-color:transparent;background:none;}""")
        elif close:
            b.setStyleSheet("""QPushButton{background:none;border:none;color:#556;
                padding:2px 8px;border-radius:4px;font-size:13px;}
                QPushButton:hover{background:rgba(234,67,53,25);color:#ea4335;}""")
        elif reset:
            b.setStyleSheet("""QPushButton{background:none;border:none;color:#556;
                padding:2px 8px;border-radius:4px;font-size:15px;}
                QPushButton:hover{background:rgba(244,164,0,20);color:#f4a400;}
                QPushButton:disabled{color:#2a2e4a;}""")
        elif panic:
            b.setStyleSheet("""QPushButton{background:none;border:none;color:#3a2a2a;
                padding:2px 6px;border-radius:4px;font-size:13px;}
                QPushButton:hover{background:rgba(234,67,53,30);color:#ea4335;}""")
        else:
            b.setStyleSheet("""QPushButton{background:none;border:none;color:#aaa;
                padding:2px 9px;border-radius:4px;font-size:13px;font-weight:600;}
                QPushButton:hover{background:rgba(255,255,255,14);color:#eee;}
                QPushButton:checked{background:rgba(66,133,244,45);color:#7ab3ff;}
                QPushButton:disabled{color:#3a3e60;}""")
        return b

    def _sep(self):
        f = QFrame(); f.setFixedSize(1,18)
        f.setStyleSheet("background:#2a2e4a;"); return f

    def _show_menu(self):
        menu = QMenu(self)
        menu.setStyleSheet("""QMenu{background:#14161e;border:1px solid #2a2e4a;
            color:#ddd;padding:4px;}
            QMenu::item{padding:6px 18px;border-radius:3px;font-size:12px;}
            QMenu::item:selected{background:rgba(66,133,244,60);}
            QMenu::item:disabled{color:#3a3e60;}
            QMenu::separator{height:1px;background:#2a2e4a;margin:3px 6px;}""")

        a = menu.addAction(f"A  {self.btn_pa.toolTip()}")
        a.setCheckable(True); a.setChecked(self.btn_pa.isChecked())
        a.triggered.connect(lambda: self.sig_preset.emit(0))
        a = menu.addAction(f"B  {self.btn_pb.toolTip()}")
        a.setCheckable(True); a.setChecked(self.btn_pb.isChecked())
        a.triggered.connect(lambda: self.sig_preset.emit(1))

        menu.addSeparator()
        a = menu.addAction("🔒  Lukitse  [F]")
        a.setCheckable(True); a.setChecked(self.btn_freeze.isChecked())
        a.triggered.connect(self.sig_freeze)
        a = menu.addAction("⊡  Palauta oletuskoko")
        a.triggered.connect(self.sig_reset_size)
        a = menu.addAction("🎯  AutoSnap  [Z]")
        a.setEnabled(HAS_WIN32); a.triggered.connect(self.sig_autosnap)

        menu.addSeparator()
        a = menu.addAction("⚙  Asetukset")
        a.setCheckable(True); a.setChecked(self.btn_settings.isChecked())
        a.triggered.connect(self.sig_settings)
        a = menu.addAction("⬇  Vie tiedostoon  [Ctrl+S]")
        a.setEnabled(self.btn_export.isEnabled()); a.triggered.connect(self.sig_export)
        a = menu.addAction("⟳  Nollaa puskuri")
        a.setEnabled(self.btn_reset.isEnabled()); a.triggered.connect(self.sig_reset)

        menu.addSeparator()
        if self._interval_active:
            a = menu.addAction("⏹  Pysäytä autokaappaus")
        else:
            a = menu.addAction("⏱  Autokaappaus...")
        a.triggered.connect(self.sig_interval)

        menu.addSeparator()
        a = menu.addAction("🚨  Panic"); a.triggered.connect(self.sig_panic)
        a = menu.addAction("✕  Piilota  [Esc]"); a.triggered.connect(self.window().hide)

        menu.exec_(self.btn_menu.mapToGlobal(self.btn_menu.rect().bottomLeft()))

    def _preset_btn(self, label):
        b = QPushButton(label); b.setFixedSize(22,22); b.setCheckable(True)
        b.setStyleSheet("""QPushButton{background:rgba(66,133,244,20);
            border:1px solid rgba(66,133,244,55);color:#5a83c0;
            border-radius:4px;font-size:10px;font-weight:700;}
            QPushButton:hover{background:rgba(66,133,244,55);color:#7ab3ff;}
            QPushButton:checked{background:rgba(66,133,244,110);
            border-color:#4285f4;color:#fff;}""")
        return b

    def update_preset(self, active, names=None):
        self.btn_pa.setChecked(active == 0)
        self.btn_pb.setChecked(active == 1)
        if names:
            self.btn_pa.setToolTip(names[0]); self.btn_pb.setToolTip(names[1])

    def update_counter(self, n, mx, pct):
        self.counter_lbl.setText(f"{n}/{mx}")
        self.btn_export.setEnabled(n > 0)
        self.btn_reset.setEnabled(n > 0)

    def set_interval_active(self, on):
        self._interval_active = on

    def set_frozen(self, on):
        self._frozen = on
        self.btn_freeze.setChecked(on)
        self.update()

    def mousePressEvent(self, e):
        if e.button() == Qt.LeftButton and not self._frozen:
            self._drag_pos = e.globalPos() - self.window().pos()

    def mouseMoveEvent(self, e):
        if self._drag_pos and (e.buttons() & Qt.LeftButton) and not self._frozen:
            self.window().move(e.globalPos() - self._drag_pos)

    def mouseReleaseEvent(self, _): self._drag_pos = None

    def paintEvent(self, _):
        p = QPainter(self); p.fillRect(self.rect(), C_BG)
        border = C_FREEZE if self._frozen else C_BORDER
        p.setPen(QPen(border, 1)); r = self.rect().adjusted(0,0,-1,0)
        p.drawLine(r.topLeft(), r.topRight())
        p.drawLine(r.topLeft(), r.bottomLeft())
        p.drawLine(r.topRight(), r.bottomRight())


# ── Capture area ──────────────────────────────────────────────────────────────
_DROP_EXTS = {'.png', '.jpg', '.jpeg', '.webp', '.bmp', '.gif', '.tiff'}

class CaptureArea(QWidget):
    sig_drop = pyqtSignal(list)

    def __init__(self, parent=None):
        super().__init__(parent)
        self.setAttribute(Qt.WA_TranslucentBackground)
        self.setAcceptDrops(True)
        self._drop_hover = False

    def dragEnterEvent(self, e):
        if e.mimeData().hasUrls():
            if any(os.path.splitext(u.toLocalFile())[1].lower() in _DROP_EXTS
                   for u in e.mimeData().urls()):
                e.acceptProposedAction()
                self._drop_hover = True; self.update(); return
        e.ignore()

    def dragMoveEvent(self, e):
        if self._drop_hover: e.acceptProposedAction()

    def dragLeaveEvent(self, e):
        self._drop_hover = False; self.update()

    def dropEvent(self, e):
        self._drop_hover = False; self.update()
        paths = [u.toLocalFile() for u in e.mimeData().urls()
                 if os.path.splitext(u.toLocalFile())[1].lower() in _DROP_EXTS]
        if paths: self.sig_drop.emit(paths)
        e.acceptProposedAction()

    def paintEvent(self, _):
        p = QPainter(self); p.setRenderHint(QPainter.Antialiasing)
        r = self.rect()
        frozen = getattr(self.window(), "_frozen", False)
        if frozen:
            border, overlay = C_FREEZE, QColor(244,164,0,12)
        elif self._drop_hover:
            border, overlay = QColor("#4285f4"), QColor(66,133,244,30)
        else:
            border, overlay = C_BORDER, C_OVERLAY
        p.fillRect(r, overlay)
        p.setPen(QPen(border, 1.5))
        p.drawRect(r.adjusted(1,0,-1,-1))
        if self._drop_hover:
            p.setFont(QFont("Consolas", 11))
            p.setPen(QColor(130,180,255,210))
            p.drawText(r, Qt.AlignCenter, "⬇  Pudota kuvat tähän")
        else:
            p.setPen(QColor(130,180,255,120))
            p.setFont(QFont("Consolas", 9))
            p.drawText(r.adjusted(0,0,-7,-5), Qt.AlignRight|Qt.AlignBottom,
                       f"{self.width()} × {self.height()} px")


# ── Thumbnail strip ───────────────────────────────────────────────────────────
class ThumbStrip(QFrame):
    sig_delete = pyqtSignal(int)

    def __init__(self, parent=None):
        super().__init__(parent)
        self.setObjectName("strip")
        self.setStyleSheet("""QFrame#strip{background:rgba(14,16,30,248);
            border:1px solid rgba(66,133,244,80);border-radius:6px;}""")
        self._lay = QHBoxLayout(self)
        self._lay.setContentsMargins(8,6,8,6); self._lay.setSpacing(6)
        self._lay.addStretch(); self.hide()

    def refresh(self, buffer):
        while self._lay.count():
            item = self._lay.takeAt(0)
            if item.widget(): item.widget().deleteLater()
        if not len(buffer):
            lbl = QLabel("Ei kaappauksia")
            lbl.setStyleSheet("color:#3a3e60;font-size:11px;")
            self._lay.addWidget(lbl)
            self.setFixedHeight(46); return
        for i, entry in enumerate(buffer.items):
            t = _ThumbItem(i, entry["pixmap"], entry, self)
            t.sig_delete.connect(self.sig_delete)
            self._lay.addWidget(t)
        self._lay.addStretch()
        self.setFixedHeight(82)

    def toggle(self, buffer):
        if self.isVisible(): self.hide()
        else: self.refresh(buffer); self.show(); self.raise_()


class _ThumbItem(QWidget):
    sig_delete = pyqtSignal(int)

    def __init__(self, index, pixmap, entry, parent=None):
        super().__init__(parent)
        self.index = index; self._pixmap = pixmap; self._entry = entry
        DISP_H = 60
        aspect = max(1, pixmap.height()) / max(1, pixmap.width())
        disp_w = max(40, int(DISP_H / aspect))
        self.setFixedSize(disp_w, DISP_H)

        scaled = pixmap.scaled(disp_w, DISP_H, Qt.KeepAspectRatioByExpanding,
                               Qt.SmoothTransformation)
        QLabel(self).setPixmap(scaled)
        self.findChild(QLabel).setGeometry(0,0,disp_w,DISP_H)

        num = QLabel(f"#{index+1}", self)
        num.setGeometry(2,2,24,14); num.setAlignment(Qt.AlignCenter)
        num.setStyleSheet("background:rgba(0,0,0,155);color:#bbb;font-size:9px;border-radius:2px;")

        btn = QPushButton("✕", self)
        btn.setGeometry(disp_w-22,2,20,14)
        btn.setStyleSheet("background:rgba(200,30,30,180);color:#fff;font-size:9px;border:none;border-radius:2px;")
        btn.setCursor(Qt.PointingHandCursor)
        btn.clicked.connect(lambda: self.sig_delete.emit(self.index))

        self.setStyleSheet("QWidget{border:1px solid #2a2e4a;border-radius:3px;}"
                           "QWidget:hover{border-color:#4285f4;}")
        self._drag_start = None

    # Drag & drop — vedä thumbnail Exploreriin tai toiseen sovellukseen
    def mousePressEvent(self, e):
        if e.button() == Qt.LeftButton:
            self._drag_start = e.pos()

    def mouseMoveEvent(self, e):
        if not (e.buttons() & Qt.LeftButton) or self._drag_start is None: return
        if (e.pos() - self._drag_start).manhattanLength() < 10: return

        # Tallenna temp-tiedostoon drag:ia varten
        tmp = tempfile.NamedTemporaryFile(suffix=".png", delete=False)
        tmp.close()
        self._pixmap.save(tmp.name, "PNG")

        mime = QMimeData()
        mime.setUrls([QUrl.fromLocalFile(tmp.name)])
        drag = QDrag(self)
        drag.setMimeData(mime)
        drag.setPixmap(self._pixmap.scaled(80, 50, Qt.KeepAspectRatio, Qt.SmoothTransformation))
        drag.exec_(Qt.CopyAction)
        # Siivoa temp tiedosto myöhemmin
        QTimer.singleShot(5000, lambda: secure_delete(tmp.name))
        self._drag_start = None


# ── Settings panel ────────────────────────────────────────────────────────────
class SettingsPanel(QFrame):
    sig_export = pyqtSignal()
    sig_clear  = pyqtSignal()

    def __init__(self):
        super().__init__(None, Qt.Tool | Qt.FramelessWindowHint | Qt.WindowStaysOnTopHint)
        self.setAttribute(Qt.WA_DeleteOnClose, False)
        self.setObjectName("sp")
        self.setFixedWidth(252)
        self.setStyleSheet("""
            QFrame#sp{background:rgba(14,16,30,254);border:1px solid rgba(66,133,244,100);border-radius:8px;}
            QLabel{color:#778;font-size:11px;}
            QSpinBox,QComboBox,QLineEdit{background:#191b2e;border:1px solid #2a2e4a;
                color:#ddd;padding:3px 7px;border-radius:4px;font-size:11px;}
            QSpinBox:focus,QComboBox:focus,QLineEdit:focus{border-color:#4285f4;}
            QComboBox::drop-down{border:none;}
            QAbstractItemView{background:#191b2e;color:#ddd;selection-background-color:#4285f4;}
            QSlider::groove:horizontal{height:4px;background:#2a2e4a;border-radius:2px;}
            QSlider::handle:horizontal{width:12px;height:12px;background:#4285f4;
                border-radius:6px;margin:-4px 0;}
            QSlider::sub-page:horizontal{background:#4285f4;border-radius:2px;}
        """)
        self._drag_pos = None
        self._presets = [{}, {}]
        self._active_preset = -1
        self._build(); self.hide()

    def mousePressEvent(self, e):
        if e.button() == Qt.LeftButton and e.y() < 30:
            self._drag_pos = e.globalPos() - self.pos()

    def mouseMoveEvent(self, e):
        if self._drag_pos and (e.buttons() & Qt.LeftButton):
            self.move(e.globalPos() - self._drag_pos)

    def mouseReleaseEvent(self, _): self._drag_pos = None

    def _build(self):
        lay = QVBoxLayout(self)
        lay.setContentsMargins(0,0,0,12); lay.setSpacing(0)

        # ── Otsikkorivi (veto + sulku) ─────────────────────────────────────
        hdr = QWidget(); hdr.setFixedHeight(30); hdr.setCursor(Qt.SizeAllCursor)
        hdr.setStyleSheet("background:transparent;")
        hl = QHBoxLayout(hdr); hl.setContentsMargins(12,0,8,0); hl.setSpacing(0)
        lbl = QLabel("⚙  Asetukset")
        lbl.setStyleSheet("color:#7ab3ff;font-weight:700;font-size:11px;letter-spacing:0.5px;")
        hl.addWidget(lbl); hl.addStretch()
        x_btn = QPushButton("✕"); x_btn.setFixedSize(22,22)
        x_btn.setCursor(Qt.PointingHandCursor)
        x_btn.setStyleSheet("QPushButton{background:none;border:none;color:#445;font-size:12px;}"
                            "QPushButton:hover{color:#ea4335;background:rgba(234,67,53,20);border-radius:4px;}")
        x_btn.clicked.connect(self.hide); hl.addWidget(x_btn)
        lay.addWidget(hdr)

        div0 = QFrame(); div0.setFrameShape(QFrame.HLine)
        div0.setStyleSheet("background:#1e2038;border:none;max-height:1px;margin:0;")
        lay.addWidget(div0)

        inner = QWidget()
        ilay = QVBoxLayout(inner); ilay.setContentsMargins(12,10,12,0); ilay.setSpacing(7)
        lay = ilay  # redirect rest of _build to inner layout

        self._hdr("PRESETIT", lay)
        for i, (letter, clr) in enumerate([("A","#4285f4"),("B","#34a853")]):
            r = QHBoxLayout(); r.setSpacing(6)
            badge = QLabel(letter); badge.setFixedSize(18,18); badge.setAlignment(Qt.AlignCenter)
            badge.setStyleSheet(f"background:{clr};color:#fff;border-radius:3px;"
                                "font-weight:700;font-size:10px;")
            r.addWidget(badge)
            ne = QLineEdit(f"Preset {letter}"); ne.setFixedWidth(104)
            setattr(self, f"edit_preset_{'ab'[i]}", ne); r.addWidget(ne)
            r.addStretch()
            sb = QPushButton("💾"); sb.setFixedSize(24,24)
            sb.setToolTip(f"Tallenna nykyiset asetukset presetiksi {letter}")
            sb.setStyleSheet("QPushButton{background:#1a1c2e;border:1px solid #2a2e4a;"
                             "color:#aaa;border-radius:4px;font-size:11px;}"
                             "QPushButton:hover{background:#2a2e4a;color:#ddd;}")
            sb.clicked.connect(lambda _, idx=i: self.save_preset(idx))
            r.addWidget(sb); lay.addLayout(r)
        lay.addWidget(self._div())

        self._hdr("PUSKURI", lay)
        lay.addLayout(self._row("Max kuvaa",    self._spin("spin_img", 1,100, 8,  64)))
        lay.addLayout(self._row("Max koko (MB)", self._spin("spin_mb",  1,500,50,  64)))
        self.cb_behavior = QComboBox()
        self.cb_behavior.addItems(["Korvaa vanhin","Pysäytä","Kysy"])
        lay.addLayout(self._row("Kun täynnä", self.cb_behavior))
        lay.addWidget(self._div())

        self._hdr("AUTO-CLEAR", lay)
        self._auto_clear_row = self._tog_row("auto_clear","Auto-tyhjennys")
        lay.addLayout(self._auto_clear_row)
        self._clear_delay_row = self._row("Aikaväli (min)", self._spin("spin_clear", 1,60,10, 56))
        lay.addLayout(self._clear_delay_row)
        self.tog_auto_clear.toggled.connect(lambda on: self._set_row_enabled(self._clear_delay_row, on))
        self._set_row_enabled(self._clear_delay_row, False)
        lay.addWidget(self._div())

        self._hdr("AUTOKAAPPAUS", lay)
        lay.addLayout(self._row("Aikaväli (s)", self._spin("spin_interval", 1, 60, 3, 56)))
        self.cb_interval_full = QComboBox()
        self.cb_interval_full.addItems(["Pysäytä", "Korvaa vanhin"])
        lay.addLayout(self._row("Kun täynnä", self.cb_interval_full))
        lay.addWidget(self._div())

        self._hdr("VIENTI", lay)
        self.cb_after = QComboBox()
        self.cb_after.addItems(["Tyhjennä puskuri","Pidä kuvat","Kysy"])
        lay.addLayout(self._row("Viennin jälkeen", self.cb_after))

        self._tog_row("auto_export","Auto-vienti täyttyessä", lay)
        self._auto_last_row = self._tog_row("auto_last","→ Vie viimeksi käytettyyn")
        lay.addLayout(self._auto_last_row)
        self.tog_auto_export.toggled.connect(self._on_auto_toggled)
        self._on_auto_toggled(False)
        lay.addWidget(self._div())

        self._hdr("TIEDOSTO", lay)
        self.cb_fmt = QComboBox()
        self.cb_fmt.addItems(["PNG","JPEG","WebP"])
        if not HAS_PDF:
            pass  # kaikki kuvaformaatit toimii aina
        lay.addLayout(self._row("Kuvaformaatti", self.cb_fmt))

        self._quality_row = self._row("Laatu", self._slider("sld_quality", 50,100,85))
        self.qlabel = QLabel("85")
        self.qlabel.setFixedWidth(26)
        self.qlabel.setStyleSheet("color:#aaa;font-size:10px;")
        self._quality_row.addWidget(self.qlabel)
        lay.addLayout(self._quality_row)
        self.cb_fmt.currentIndexChanged.connect(self._on_fmt_changed)
        self.sld_quality.valueChanged.connect(lambda v: self.qlabel.setText(str(v)))
        self._on_fmt_changed(0)

        self.cb_pdf_fmt = QComboBox()
        self.cb_pdf_fmt.addItems(["PDF","PNG-kuvat"])
        if not HAS_PDF: self.cb_pdf_fmt.model().item(0).setEnabled(False); self.cb_pdf_fmt.setCurrentIndex(1)
        lay.addLayout(self._row("Vie muodossa", self.cb_pdf_fmt))

        self._tog_row("timestamp","Aikaleima kuvaan", lay)

        lay.addWidget(QLabel("Tiedostonimi"))
        self.edit_name = QLineEdit("kaappaukset")
        lay.addWidget(self.edit_name)

        self._tog_row("auto_name","Auto-nimeäminen", lay)
        self.edit_tpl = QLineEdit("{name}_{date}_{time}")
        self.edit_tpl.setStyleSheet("font-size:10px;color:#aaa;")
        self._name_tpl_row = self.edit_tpl
        lay.addWidget(self.edit_tpl)
        self.tog_auto_name.toggled.connect(lambda on: self.edit_tpl.setEnabled(on))
        self.edit_tpl.setEnabled(False)

        self._tog_row("use_folder","Oletuskansio", lay)
        self._folder_row = QHBoxLayout()
        self.edit_folder = QLineEdit(); self.edit_folder.setPlaceholderText("Valitse kansio…")
        self.edit_folder.setReadOnly(True)
        self._folder_row.addWidget(self.edit_folder)
        self.btn_folder = QPushButton("…"); self.btn_folder.setFixedWidth(28)
        self.btn_folder.setStyleSheet("QPushButton{background:#1a1c2e;border:1px solid #2a2e4a;color:#aaa;border-radius:4px;}"
                                      "QPushButton:hover{background:#2a2e4a;}")
        self.btn_folder.clicked.connect(self._browse_folder)
        self._folder_row.addWidget(self.btn_folder)
        lay.addLayout(self._folder_row)
        self.tog_use_folder.toggled.connect(self._on_folder_toggled)
        self._on_folder_toggled(False)
        lay.addWidget(self._div())

        self._hdr("PDF", lay)
        self._tog_row("pdf_pagenums","Sivunumerot sivuille", lay)
        if HAS_OCR:
            self._tog_row("pdf_ocr","OCR-teksti PDF:ään", lay)
            lbl = QLabel("Teksti näkyy kuvien alla"); lbl.setStyleSheet("color:#446;font-size:10px;")
            lay.addWidget(lbl)
        else:
            lbl = QLabel("ⓘ OCR: pip install pytesseract"); lbl.setStyleSheet("color:#446;font-size:10px;")
            lay.addWidget(lbl)
        lay.addWidget(self._div())

        self._hdr("YKSITYISYYS", lay)
        self._tog_row("no_history","Ei historiatietoa", lay)
        lay.addWidget(self._div())

        self.btn_export = QPushButton("⬇  Vie tiedostoon")
        self.btn_export.setStyleSheet("""QPushButton{background:#4285f4;color:#fff;border:none;
            padding:7px;border-radius:5px;font-size:12px;font-weight:700;}
            QPushButton:hover{background:#3574e2;}
            QPushButton:disabled{background:#1a1c2e;color:#3a3e60;}""")
        self.btn_export.setEnabled(False)
        self.btn_export.clicked.connect(self.sig_export)
        lay.addWidget(self.btn_export)

        self.btn_clear2 = QPushButton("🗑  Tyhjennä puskuri")
        self.btn_clear2.setStyleSheet("""QPushButton{background:transparent;color:#ea4335;
            border:1px solid rgba(234,67,53,90);padding:5px;border-radius:5px;font-size:11px;}
            QPushButton:hover{background:rgba(234,67,53,25);}
            QPushButton:disabled{color:#3a3e60;border-color:#2a2e4a;}""")
        self.btn_clear2.setEnabled(False)
        self.btn_clear2.clicked.connect(self.sig_clear)
        lay.addWidget(self.btn_clear2)

        lay.addWidget(self._div())
        path_lbl = QLabel("📄  ~/.screenbox_settings.json")
        path_lbl.setStyleSheet("color:#2a3050;font-size:9px;")
        lay.addWidget(path_lbl)
        self.btn_open_cfg = QPushButton("📂  Avaa asetustiedosto")
        self.btn_open_cfg.setStyleSheet("""QPushButton{background:transparent;color:#445;
            border:1px solid #1e2038;padding:4px;border-radius:4px;font-size:10px;}
            QPushButton:hover{background:rgba(66,133,244,15);color:#7ab3ff;}""")
        self.btn_open_cfg.clicked.connect(
            lambda: os.startfile(SETTINGS_PATH) if os.path.isfile(SETTINGS_PATH) else None)
        lay.addWidget(self.btn_open_cfg)

        # Lisää inner scroll-alue ulkoiseen layoutiin
        from PyQt5.QtWidgets import QScrollArea
        scroll = QScrollArea(); scroll.setWidget(inner); scroll.setWidgetResizable(True)
        scroll.setFrameShape(QFrame.NoFrame)
        scroll.setHorizontalScrollBarPolicy(Qt.ScrollBarAlwaysOff)
        scroll.setStyleSheet("QScrollArea{background:transparent;border:none;}"
                             "QScrollBar:vertical{background:#0e101e;width:6px;border-radius:3px;}"
                             "QScrollBar::handle:vertical{background:#2a2e4a;border-radius:3px;}"
                             "QScrollBar::add-line:vertical,QScrollBar::sub-line:vertical{height:0;}")
        # outer layout = QVBoxLayout(self) set at top — access via self.layout()
        self.layout().addWidget(scroll)

    # ── Rakennusaputyökalut ───────────────────────────────────────────────────
    def _hdr(self, text, lay):
        l = QLabel(text)
        l.setStyleSheet("color:#4285f4;font-weight:700;font-size:10px;letter-spacing:1px;")
        lay.addWidget(l)

    def _div(self):
        f = QFrame(); f.setFrameShape(QFrame.HLine)
        f.setStyleSheet("background:#1e2038;border:none;max-height:1px;margin:2px 0;")
        return f

    def _row(self, lbl, widget):
        h = QHBoxLayout(); h.addWidget(QLabel(lbl)); h.addWidget(widget); return h

    def _tog_row(self, attr, label, lay=None, tooltip=""):
        h = QHBoxLayout()
        l = QLabel(label)
        if tooltip: l.setToolTip(tooltip)
        h.addWidget(l); h.addStretch()
        t = ToggleSwitch(False, self)
        setattr(self, f"tog_{attr}", t); h.addWidget(t)
        if lay: lay.addLayout(h)
        return h

    def _spin(self, attr, lo, hi, default, w):
        s = QSpinBox(); s.setRange(lo,hi); s.setValue(default); s.setFixedWidth(w)
        setattr(self, attr, s); return s

    def _slider(self, attr, lo, hi, default):
        s = QSlider(Qt.Horizontal); s.setRange(lo,hi); s.setValue(default)
        s.setFixedWidth(70); setattr(self, attr, s); return s

    def _set_row_enabled(self, row, on):
        for i in range(row.count()):
            item = row.itemAt(i)
            w = item.widget() if item else None
            if w:
                w.setEnabled(on)
                if isinstance(w, QLabel): w.setStyleSheet("" if on else "color:#3a3e60;")

    def _on_auto_toggled(self, on):
        for i in range(self._auto_last_row.count()):
            item = self._auto_last_row.itemAt(i)
            w = item.widget() if item else None
            if w:
                w.setEnabled(on)
                if isinstance(w, QLabel): w.setStyleSheet("" if on else "color:#3a3e60;")

    def _on_fmt_changed(self, idx):
        is_lossy = idx in (1, 2)  # JPEG tai WebP
        self._set_row_enabled(self._quality_row, is_lossy)
        self.qlabel.setEnabled(is_lossy)

    def _on_folder_toggled(self, on):
        for i in range(self._folder_row.count()):
            w = self._folder_row.itemAt(i).widget()
            if w: w.setEnabled(on)
            if isinstance(w, QLineEdit): w.setStyleSheet("" if on else
                "background:#141620;color:#3a3e60;border-color:#1e2038;")

    def _browse_folder(self):
        f = QFileDialog.getExistingDirectory(self, "Valitse oletuskansio",
                                             self.edit_folder.text() or os.path.expanduser("~"))
        if f: self.edit_folder.setText(f)

    # ── Serialisointi ─────────────────────────────────────────────────────────
    def to_dict(self):
        d = {
            "max_images":  self.spin_img.value(),
            "max_mb":      self.spin_mb.value(),
            "behavior":    self.cb_behavior.currentIndex(),
            "after":       self.cb_after.currentIndex(),
            "auto_clear":  self.tog_auto_clear.is_checked(),
            "clear_delay": self.spin_clear.value(),
            "auto_export": self.tog_auto_export.is_checked(),
            "auto_last":   self.tog_auto_last.is_checked(),
            "img_fmt":     self.cb_fmt.currentIndex(),
            "quality":     self.sld_quality.value(),
            "pdf_fmt":     self.cb_pdf_fmt.currentIndex(),
            "filename":    self.edit_name.text(),
            "auto_name":   self.tog_auto_name.is_checked(),
            "name_tpl":    self.edit_tpl.text(),
            "use_folder":  self.tog_use_folder.is_checked(),
            "folder":      self.edit_folder.text(),
            "pdf_pagenums":self.tog_pdf_pagenums.is_checked(),
            "no_history":  self.tog_no_history.is_checked(),
            "timestamp":   self.tog_timestamp.is_checked(),
            "interval_secs": self.spin_interval.value(),
            "interval_full": self.cb_interval_full.currentIndex(),
        }
        if HAS_OCR: d["pdf_ocr"] = self.tog_pdf_ocr.is_checked()
        d["_presets"] = self._presets
        return d

    def from_dict(self, d):
        self.spin_img.setValue(d.get("max_images", 8))
        self.spin_mb.setValue(d.get("max_mb", 50))
        self.cb_behavior.setCurrentIndex(d.get("behavior", 0))
        self.cb_after.setCurrentIndex(d.get("after", 0))
        self.tog_auto_clear.set_checked(d.get("auto_clear", False), emit=False)
        self.spin_clear.setValue(d.get("clear_delay", 10))
        self._set_row_enabled(self._clear_delay_row, d.get("auto_clear", False))
        self.tog_auto_export.set_checked(d.get("auto_export", False), emit=False)
        self.tog_auto_last.set_checked(d.get("auto_last", False), emit=False)
        self._on_auto_toggled(d.get("auto_export", False))
        self.cb_fmt.setCurrentIndex(d.get("img_fmt", 0))
        self.sld_quality.setValue(d.get("quality", 85))
        self.qlabel.setText(str(d.get("quality", 85)))
        self.cb_pdf_fmt.setCurrentIndex(d.get("pdf_fmt", 0))
        self.edit_name.setText(d.get("filename", "kaappaukset"))
        self.tog_auto_name.set_checked(d.get("auto_name", False), emit=False)
        self.edit_tpl.setText(d.get("name_tpl", "{name}_{date}_{time}"))
        self.edit_tpl.setEnabled(d.get("auto_name", False))
        self.tog_use_folder.set_checked(d.get("use_folder", False), emit=False)
        self.edit_folder.setText(d.get("folder", ""))
        self._on_folder_toggled(d.get("use_folder", False))
        self.tog_pdf_pagenums.set_checked(d.get("pdf_pagenums", False), emit=False)
        self.tog_no_history.set_checked(d.get("no_history", False), emit=False)
        self.tog_timestamp.set_checked(d.get("timestamp", False), emit=False)
        self.spin_interval.setValue(d.get("interval_secs", 3))
        self.cb_interval_full.setCurrentIndex(d.get("interval_full", 0))
        if HAS_OCR: self.tog_pdf_ocr.set_checked(d.get("pdf_ocr", False), emit=False)
        raw = d.get("_presets", [{}, {}])
        self._presets = (raw + [{}, {}])[:2]
        for i, letter in enumerate("ab"):
            p = self._presets[i]
            name = p.get("_name", f"Preset {'AB'[i]}") if p else f"Preset {'AB'[i]}"
            getattr(self, f"edit_preset_{letter}").setText(name)

    # ── Propertyt ─────────────────────────────────────────────────────────────
    @property
    def max_images(self):   return self.spin_img.value()
    @property
    def max_mb(self):       return self.spin_mb.value()
    @property
    def behavior(self):     return ["ring","stop","warn"][self.cb_behavior.currentIndex()]
    @property
    def after_export(self): return ["clear","keep","ask"][self.cb_after.currentIndex()]
    @property
    def auto_export(self):  return self.tog_auto_export.is_checked()
    @property
    def auto_last(self):    return self.tog_auto_last.is_checked()
    @property
    def img_fmt(self):      return ["PNG","JPEG","WebP"][self.cb_fmt.currentIndex()]
    @property
    def quality(self):      return self.sld_quality.value()
    @property
    def pdf_fmt(self):      return "pdf" if self.cb_pdf_fmt.currentIndex()==0 else "imgs"
    @property
    def filename(self):     return self.edit_name.text().strip() or "kaappaukset"
    @property
    def auto_name(self):    return self.tog_auto_name.is_checked()
    @property
    def name_template(self):return self.edit_tpl.text() or "{name}_{date}_{time}"
    @property
    def use_folder(self):   return self.tog_use_folder.is_checked()
    @property
    def default_folder(self):
        f = self.edit_folder.text().strip()
        return f if (f and os.path.isdir(f)) else None
    @property
    def pdf_pagenums(self): return self.tog_pdf_pagenums.is_checked()
    @property
    def no_history(self):   return self.tog_no_history.is_checked()
    @property
    def pdf_ocr(self):      return HAS_OCR and self.tog_pdf_ocr.is_checked()
    @property
    def interval_secs(self): return self.spin_interval.value()
    @property
    def interval_full(self):    return ["stop","ring"][self.cb_interval_full.currentIndex()]
    @property
    def timestamp_overlay(self): return self.tog_timestamp.is_checked()

    def update_buttons(self, has_items):
        self.btn_export.setEnabled(has_items)
        self.btn_clear2.setEnabled(has_items)

    # ── Presetit ──────────────────────────────────────────────────────────────
    def save_preset(self, i):
        d = self.to_dict()
        d["_name"] = getattr(self, f"edit_preset_{'ab'[i]}").text().strip() or f"Preset {'AB'[i]}"
        self._presets[i] = d
        self._active_preset = i

    def load_preset(self, i):
        d = self._presets[i]
        if not d: return False
        name = d.get("_name", f"Preset {'AB'[i]}")
        self.from_dict(d)
        getattr(self, f"edit_preset_{'ab'[i]}").setText(name)
        self._active_preset = i
        return True

    def get_preset_name(self, i):
        d = self._presets[i]
        return d.get("_name", f"Preset {'AB'[i]}") if d else f"Preset {'AB'[i]}"

    def preset_saved(self, i): return bool(self._presets[i])


# ── Recent PDFs ───────────────────────────────────────────────────────────────
class RecentPDFs:
    def __init__(self): self._items = []; self._load()

    def record(self, path, pages, privacy=False):
        if privacy: return
        self._items = [i for i in self._items if i["path"] != path]
        self._items.insert(0, {"path": path, "pages": pages,
                                "last_used": datetime.now().isoformat(timespec="seconds")})
        self._items = self._items[:MAX_RECENTS]; self._save()

    def valid_items(self):
        ok = [i for i in self._items if os.path.isfile(i["path"])]
        if len(ok) != len(self._items): self._items = ok; self._save()
        return ok

    def wipe(self): self._items = []; secure_delete(RECENTS_PATH)

    def _load(self):
        try:
            with open(RECENTS_PATH, encoding="utf-8") as f: self._items = json.load(f)
        except: self._items = []

    def _save(self):
        try:
            with open(RECENTS_PATH, "w", encoding="utf-8") as f:
                json.dump(self._items, f, indent=2)
        except OSError: pass


# ── PDF Bumper dialog ─────────────────────────────────────────────────────────
class PDFBumperDialog(QWidget):
    PANEL_W = 340

    def __init__(self, recents, default_name, parent=None):
        super().__init__(parent, Qt.Dialog|Qt.FramelessWindowHint|Qt.WindowStaysOnTopHint)
        self.setAttribute(Qt.WA_TranslucentBackground)
        self.setAttribute(Qt.WA_DeleteOnClose)
        self.result = None; self._recents = recents
        self._default = default_name; self._radio = {}; self._selected = "__new__"
        self._drag_pos = None; self._build(); self._select("__new__"); self.adjustSize()

    def _build(self):
        outer = QVBoxLayout(self); outer.setContentsMargins(0,0,0,0)
        card = QFrame(self); card.setObjectName("card"); card.setFixedWidth(self.PANEL_W)
        card.setStyleSheet("""QFrame#card{background:rgba(14,16,30,254);
            border:1px solid rgba(66,133,244,120);border-radius:10px;}""")
        outer.addWidget(card)
        lay = QVBoxLayout(card); lay.setContentsMargins(0,0,0,12); lay.setSpacing(0)

        hdr = QWidget(); hdr.setFixedHeight(36); hdr.setCursor(Qt.SizeAllCursor)
        hdr.mousePressEvent   = lambda e: setattr(self,"_drag_pos", e.globalPos()-self.pos()) if e.button()==Qt.LeftButton else None
        hdr.mouseMoveEvent    = lambda e: self.move(e.globalPos()-self._drag_pos) if self._drag_pos and e.buttons()&Qt.LeftButton else None
        hdr.mouseReleaseEvent = lambda e: setattr(self,"_drag_pos",None)
        hl = QHBoxLayout(hdr); hl.setContentsMargins(14,0,8,0)
        t = QLabel("Vie PDF-tiedostoon"); t.setStyleSheet("color:#7ab3ff;font-weight:700;font-size:12px;")
        hl.addWidget(t); hl.addStretch()
        x = QPushButton("✕"); x.setFixedSize(22,22)
        x.setStyleSheet("QPushButton{background:none;border:none;color:#445;font-size:13px;}"
                        "QPushButton:hover{color:#ea4335;}"); x.clicked.connect(self.close)
        hl.addWidget(x); lay.addWidget(hdr)

        div = QFrame(); div.setFrameShape(QFrame.HLine)
        div.setStyleSheet("background:#1e2038;border:none;max-height:1px;margin:0 12px;")
        lay.addWidget(div); lay.addSpacing(6)

        lay.addWidget(self._row("__new__","📄","Luo uusi PDF",f"{self._default}.pdf"))
        items = self._recents.valid_items()
        if items:
            sep = QLabel("  Lisää olemassa olevaan:")
            sep.setStyleSheet("color:#3a3e60;font-size:10px;font-weight:700;letter-spacing:0.8px;padding:4px 14px 2px;")
            lay.addWidget(sep)
            for e in items:
                ts = e["last_used"][11:16]
                lay.addWidget(self._row(e["path"],"📋",os.path.basename(e["path"]),
                                        f"{e['pages']} sivua  ·  {ts}"))
        lay.addSpacing(8)

        br = QHBoxLayout(); br.setContentsMargins(12,0,12,0); br.setSpacing(8)
        cn = QPushButton("Peruuta"); cn.setStyleSheet("""QPushButton{background:transparent;color:#778;
            border:1px solid #2a2e4a;padding:6px 16px;border-radius:5px;font-size:12px;}
            QPushButton:hover{background:rgba(255,255,255,8);color:#aaa;}""")
        cn.clicked.connect(self.close); br.addWidget(cn)
        self._ok = QPushButton("Vie  →"); self._ok.setStyleSheet("""QPushButton{background:#4285f4;
            color:#fff;border:none;padding:6px 20px;border-radius:5px;font-size:12px;font-weight:700;}
            QPushButton:hover{background:#3574e2;}""")
        self._ok.clicked.connect(self._confirm); br.addWidget(self._ok)
        lay.addLayout(br)

    def _row(self, key, icon, title, subtitle):
        row = QFrame(); row.setObjectName("row"); row.setFixedHeight(50)
        row.setCursor(Qt.PointingHandCursor)
        row.setStyleSheet("QFrame#row{background:transparent;border-radius:6px;margin:0 8px;}"
                          "QFrame#row:hover{background:rgba(66,133,244,15);}")
        row.mousePressEvent = lambda e, k=key: self._select(k)
        rl = QHBoxLayout(row); rl.setContentsMargins(10,6,10,6); rl.setSpacing(10)
        dot = QLabel(); dot.setFixedSize(16,16); dot.setObjectName(f"d_{id(key)}")
        self._radio[key] = dot; rl.addWidget(dot)
        rl.addWidget(QLabel(icon))
        tc = QVBoxLayout(); tc.setSpacing(1)
        t = QLabel(title); t.setStyleSheet("color:#ddd;font-size:12px;font-weight:600;background:transparent;")
        s = QLabel(subtitle); s.setStyleSheet("color:#556;font-size:10px;background:transparent;")
        tc.addWidget(t); tc.addWidget(s); rl.addLayout(tc); rl.addStretch()
        return row

    def _select(self, key):
        self._selected = key
        on  = "border:2px solid #4285f4;border-radius:8px;background:#4285f4;"
        off = "border:2px solid #2a2e4a;border-radius:8px;background:transparent;"
        for k, d in self._radio.items(): d.setStyleSheet(on if k==key else off)
        self._ok.setText("Luo uusi  →" if key=="__new__" else "Lisää  →")

    def _confirm(self): self.result = self._selected; self.close()

    def exec(self):
        from PyQt5.QtCore import QEventLoop
        self._loop = QEventLoop()
        self.destroyed.connect(self._loop.quit)
        self.show(); self._loop.exec_()
        return self.result


# ── Pää-ikkuna ────────────────────────────────────────────────────────────────
class ScreenBox(QWidget):
    def __init__(self):
        super().__init__()
        self.setWindowTitle("ScreenBox")
        self.setWindowFlags(Qt.FramelessWindowHint|Qt.WindowStaysOnTopHint|Qt.Tool)
        self.setAttribute(Qt.WA_TranslucentBackground)
        self.setAttribute(Qt.WA_DontCreateNativeAncestors)

        self.buffer  = CaptureBuffer()
        self.recents = RecentPDFs()
        self._frozen = False
        self._setup_ui()
        self._setup_tray()
        self._setup_autoclear()
        self._setup_interval()
        self._load_settings()

    # ── UI ────────────────────────────────────────────────────────────────────
    def _setup_ui(self):
        root = QVBoxLayout(self)
        root.setContentsMargins(0,0,0,0); root.setSpacing(0)

        self.toolbar = Toolbar(self)
        self.toolbar.sig_capture.connect(self._capture)
        self.toolbar.sig_settings.connect(self._toggle_settings)
        self.toolbar.sig_export.connect(self._export)
        self.toolbar.sig_counter.connect(self._toggle_thumbs)
        self.toolbar.sig_reset.connect(self._reset_buffer)
        self.toolbar.sig_freeze.connect(self._toggle_freeze)
        self.toolbar.sig_panic.connect(self._panic)
        self.toolbar.sig_preset.connect(self._load_preset)
        self.toolbar.sig_autosnap.connect(self._start_autosnap)
        self.toolbar.sig_reset_size.connect(self._reset_size)
        self.toolbar.sig_import.connect(self._import_images)
        self.toolbar.sig_interval.connect(self._toggle_interval)
        root.addWidget(self.toolbar)

        self.area = CaptureArea(self); root.addWidget(self.area, 1)
        self.area.sig_drop.connect(self._drop_images)

        self.strip = ThumbStrip(self.area)
        self.strip.sig_delete.connect(self._delete_image)

        self.settings = SettingsPanel()
        self.settings.sig_export.connect(self._export)
        self.settings.sig_clear.connect(self._clear)

        self._handles = [ResizeHandle(d, self) for d in ("nw","n","ne","e","se","s","sw","w")]

        self._toast_lbl = QLabel(self)
        self._toast_lbl.setStyleSheet("""QLabel{background:rgba(14,16,30,248);color:#ccc;
            border:1px solid rgba(66,133,244,110);border-radius:6px;padding:6px 14px;font-size:12px;}""")
        self._toast_lbl.setAlignment(Qt.AlignCenter); self._toast_lbl.hide()
        self._toast_timer = QTimer(self); self._toast_timer.setSingleShot(True)
        self._toast_timer.timeout.connect(self._toast_lbl.hide)

    # ── System tray ───────────────────────────────────────────────────────────
    def _setup_tray(self):
        # Tee ohjelmallinen ikoni
        px = QPixmap(22, 22); px.fill(Qt.transparent)
        p = QPainter(px); p.setRenderHint(QPainter.Antialiasing)
        p.setBrush(C_ACCENT); p.setPen(Qt.NoPen); p.drawRoundedRect(2,2,18,18,4,4)
        p.setBrush(QColor(255,255,255,200)); p.drawRect(5,7,12,8)
        p.setBrush(C_BG); p.drawRect(7,9,8,4); p.end()

        self._tray = QSystemTrayIcon(QIcon(px), self)
        menu = QMenu()
        menu.setStyleSheet("""QMenu{background:#14161e;border:1px solid #2a2e4a;color:#ddd;padding:4px;}
            QMenu::item{padding:5px 18px;border-radius:3px;}
            QMenu::item:selected{background:rgba(66,133,244,60);}""")

        act_show = QAction("Näytä / Piilota", self)
        act_show.triggered.connect(self._tray_toggle)
        act_cap  = QAction("📸 Kaappaa", self)
        act_cap.triggered.connect(self._capture)
        act_quit = QAction("Sulje", self)
        act_quit.triggered.connect(QApplication.quit)

        menu.addAction(act_show); menu.addAction(act_cap)
        menu.addSeparator(); menu.addAction(act_quit)
        self._tray.setContextMenu(menu)
        self._tray.activated.connect(lambda r: self._tray_toggle() if r==QSystemTrayIcon.Trigger else None)
        self._tray.show()

    def _tray_toggle(self):
        if self.isVisible():
            self.settings.hide(); self.toolbar.btn_settings.setChecked(False)
            self._save_settings(); self.hide()
        else:
            self.show(); self.raise_()

    # ── Interval capture ──────────────────────────────────────────────────────
    def _setup_interval(self):
        self._interval_timer = QTimer(self)
        self._interval_timer.timeout.connect(self._interval_tick)
        self._capturing = False

    def _toggle_interval(self):
        if self._interval_timer.isActive():
            self._interval_timer.stop()
            self.toolbar.set_interval_active(False)
            self._toast("⏹  Autokaappaus pysäytetty")
        else:
            secs = self.settings.interval_secs
            self._interval_timer.start(secs * 1000)
            self._interval_tick()
            self.toolbar.set_interval_active(True)
            self._toast(f"⏱  Autokaappaus käynnissä  ({secs} s)")

    def _interval_tick(self):
        if self._capturing: return
        full = (len(self.buffer) >= self.settings.max_images or
                self.buffer.total_mb() >= self.settings.max_mb)
        if full:
            if self.settings.interval_full == "stop":
                self._interval_timer.stop()
                self.toolbar.set_interval_active(False)
                self._toast("⏹  Autokaappaus päättyi — puskuri täynnä")
                return
            else:  # ring — poista vanhin ennen kaappausta
                self.buffer.remove(0)
        self._capturing = True
        try:
            self._do_capture()
        finally:
            self._capturing = False

    # ── Auto-clear ────────────────────────────────────────────────────────────
    def _setup_autoclear(self):
        self._clear_timer = QTimer(self)
        self._clear_timer.setSingleShot(True)
        self._clear_timer.timeout.connect(self._autoclear_fired)

    def _reset_clear_timer(self):
        s = self.settings
        if s.tog_auto_clear.is_checked() and len(self.buffer):
            self._clear_timer.start(s.spin_clear.value() * 60 * 1000)
        else:
            self._clear_timer.stop()

    def _autoclear_fired(self):
        if len(self.buffer):
            self.buffer.clear(); self.strip.hide()
            self._update_ui(); self._toast("⏱  Auto-tyhjennys suoritettu")

    # ── Layout ────────────────────────────────────────────────────────────────
    def resizeEvent(self, e):
        super().resizeEvent(e)
        self._place_handles(); self._place_floats()

    def _place_handles(self):
        w, h = self.width(), self.height()
        C = ResizeHandle.CORNER
        E = ResizeHandle.EDGE
        specs = {
            "nw": (0,   0,   C,     C),
            "n":  (C,   0,   w-2*C, E),
            "ne": (w-C, 0,   C,     C),
            "e":  (w-E, C,   E,     h-2*C),
            "se": (w-C, h-C, C,     C),
            "s":  (C,   h-E, w-2*C, E),
            "sw": (0,   h-C, C,     C),
            "w":  (0,   C,   E,     h-2*C),
        }
        for hw in self._handles:
            x, y, ww, hh = specs[hw.direction]
            hw.setGeometry(x, y, ww, hh)
            hw.raise_(); hw.update()

    def _place_floats(self):
        aw = self.area.width()
        if self.strip.isVisible():
            self.strip.setFixedWidth(aw-16); self.strip.move(8,8); self.strip.raise_()
        if self._toast_lbl.isVisible(): self._pos_toast()

    # ── Kaappaus ──────────────────────────────────────────────────────────────
    def _capture(self):
        max_img = self.settings.max_images
        max_mb  = self.settings.max_mb
        if len(self.buffer) >= max_img or self.buffer.total_mb() >= max_mb:
            beh = self.settings.behavior
            if beh == "stop": self._toast("Puskuri täynnä — kaappaus estetty"); return
            if beh == "warn":
                r = QMessageBox.question(self, "Puskuri täynnä",
                    f"Puskuri täynnä ({len(self.buffer)} kuvaa, {self.buffer.total_mb():.1f} MB).\nLisätäänkö silti?",
                    QMessageBox.Yes|QMessageBox.No)
                if r != QMessageBox.Yes: return
            self.buffer.remove(0)
        self._do_capture()

    def _do_capture(self):
        max_img = self.settings.max_images
        sx, sy = self.x(), self.y() + TOOLBAR_H
        sw, sh = self.width(), self.height() - TOOLBAR_H

        self.hide(); QApplication.processEvents()
        from PyQt5.QtCore import QEventLoop
        lp = QEventLoop(); t = QTimer(); t.setSingleShot(True)
        t.timeout.connect(lp.quit); t.start(CAPTURE_DELAY); lp.exec_()

        shot = QApplication.primaryScreen().grabWindow(0, sx, sy, sw, sh)
        self.show()
        if self.settings.timestamp_overlay:
            shot = self._apply_timestamp(shot)

        self.buffer.add(shot, sw, sh, self.settings.img_fmt, self.settings.quality)
        if self.strip.isVisible(): self.strip.refresh(self.buffer); self._place_floats()

        self._update_ui(); self._reset_clear_timer()
        n  = len(self.buffer)
        kb = self.buffer.items[-1]["bytes"] // 1024
        self._toast(f"📸  Kuva {n}/{max_img}  ({kb} KB)  [{self.settings.img_fmt}]")

        if self.settings.auto_export and (n >= max_img or self.buffer.total_mb() >= self.settings.max_mb):
            QTimer.singleShot(300, self._auto_export)

    def _apply_timestamp(self, px: QPixmap) -> QPixmap:
        stamp = datetime.now().strftime("%Y-%m-%d  %H:%M:%S")
        result = px.copy()
        p = QPainter(result)
        p.setRenderHint(QPainter.Antialiasing)
        font_size = max(9, px.height() // 55)
        p.setFont(QFont("Consolas", font_size))
        fm = p.fontMetrics()
        tw = fm.boundingRect(stamp).width()
        th = fm.height()
        margin = 10
        p.fillRect(margin - 3, px.height() - th - margin - 3,
                   tw + 10, th + 6, QColor(0, 0, 0, 160))
        p.setPen(QColor(220, 220, 220, 230))
        p.drawText(margin + 2, px.height() - margin - 2, stamp)
        p.end()
        return result

    # ── Freeze ────────────────────────────────────────────────────────────────
    def _load_preset(self, i):
        if not self.settings.preset_saved(i):
            # Palauta napin tila — tyhjä preset ei aktivoidu
            self.toolbar.update_preset(self.settings._active_preset)
            self._toast(f"Preset {'AB'[i]} on tyhjä — tallenna ensin asetuksista 💾"); return
        self.settings.load_preset(i)
        names = [self.settings.get_preset_name(j) for j in range(2)]
        self.toolbar.update_preset(i, names)
        self._update_ui(); self._reset_clear_timer()
        self._toast(f"✓  Preset {self.settings.get_preset_name(i)} ladattu")

    def _reset_size(self):
        sg = QApplication.primaryScreen().availableGeometry()
        x = max(sg.left(), min(self.x(), sg.right()  - DEFAULT_W))
        y = max(sg.top(),  min(self.y(), sg.bottom() - DEFAULT_H))
        self.setGeometry(x, y, DEFAULT_W, DEFAULT_H)

    # ── AutoSnap ──────────────────────────────────────────────────────────────
    def _start_autosnap(self):
        if not HAS_WIN32: return
        self.settings.hide(); self.hide()
        QApplication.processEvents()

        # Pieni ohjeikkuna
        self._snap_hint = QLabel("🎯  Klikkaa kohdistettava ikkuna  ·  Esc peruuttaa", None,
                                  Qt.ToolTip | Qt.WindowStaysOnTopHint | Qt.FramelessWindowHint)
        self._snap_hint.setStyleSheet(
            "QLabel{background:rgba(14,16,30,240);color:#7ab3ff;"
            "border:1px solid rgba(66,133,244,160);border-radius:6px;"
            "padding:7px 14px;font-size:12px;}")
        self._snap_hint.adjustSize()
        sg = QApplication.primaryScreen().availableGeometry()
        self._snap_hint.move((sg.width()-self._snap_hint.width())//2, sg.top()+18)
        self._snap_hint.show()

        QApplication.setOverrideCursor(Qt.CrossCursor)
        self._snap_prev = False
        self._snap_timer = QTimer(self); self._snap_timer.setInterval(40)
        self._snap_timer.timeout.connect(self._snap_poll)
        self._snap_timer.start()

    def _snap_poll(self):
        # Esc peruuttaa
        if win32api.GetAsyncKeyState(0x1B) & 0x8000:
            self._snap_cancel(); return
        pressed = bool(win32api.GetAsyncKeyState(0x01) & 0x8000)
        if pressed and not self._snap_prev:
            self._snap_commit()
        self._snap_prev = pressed

    def _snap_cancel(self):
        self._snap_timer.stop(); self._snap_hint.hide()
        QApplication.restoreOverrideCursor()
        self.show(); self.raise_()

    def _snap_commit(self):
        self._snap_timer.stop(); self._snap_hint.hide()
        QApplication.restoreOverrideCursor()
        try:
            cx, cy = win32api.GetCursorPos()
            hwnd = win32gui.WindowFromPoint((cx, cy))
            if hwnd:
                root_hwnd = win32gui.GetAncestor(hwnd, win32con.GA_ROOT)
                if root_hwnd: hwnd = root_hwnd
            if hwnd:
                rx, ry, rx2, ry2 = win32gui.GetWindowRect(hwnd)
                w = max(rx2 - rx, MIN_W)
                h = max(ry2 - ry - TOOLBAR_H, MIN_AH)
                sg = QApplication.primaryScreen().availableGeometry()
                x = max(sg.left(), min(rx,  sg.right()  - w))
                y = max(sg.top(),  min(ry,  sg.bottom() - h - TOOLBAR_H))
                self.setGeometry(x, y, w, h + TOOLBAR_H)
                self._toast(f"🎯  Snapattu: {w}×{h} px")
        except Exception as ex:
            self._toast(f"AutoSnap virhe: {ex}")
        self.show(); self.raise_()

    def _toggle_freeze(self):
        self._frozen = not self._frozen
        self.toolbar.set_frozen(self._frozen)
        self.area.update()
        self._place_handles()
        self._toast("🔒 Lukittu" if self._frozen else "🔓 Vapautettu")

    # ── Panic ─────────────────────────────────────────────────────────────────
    def _panic(self):
        r = QMessageBox.warning(self, "⚠ Panic",
            "Poistetaan kaikki data:\n"
            "• Puskuri tyhjennetään\n"
            "• Historia poistetaan\n"
            "• Asetukset poistetaan\n\nJatketaanko?",
            QMessageBox.Yes|QMessageBox.No, QMessageBox.No)
        if r != QMessageBox.Yes: return
        self.buffer.clear()
        self.recents.wipe()
        secure_delete(SETTINGS_PATH)
        self.strip.hide(); self._update_ui()
        self._toast("🚨 Kaikki data poistettu")

    # ── Popovers ──────────────────────────────────────────────────────────────
    def _toggle_thumbs(self):
        self.settings.hide(); self.toolbar.btn_settings.setChecked(False)
        self.strip.toggle(self.buffer); self._place_floats()

    def _toggle_settings(self):
        self.strip.hide()
        if self.settings.isVisible():
            self.settings.hide()
        else:
            self._position_settings()
            self.settings.show(); self.settings.raise_()

    def _position_settings(self):
        sg = QApplication.primaryScreen().availableGeometry()
        g  = self.geometry()
        sw = self.settings.width()
        sh = self.settings.sizeHint().height()
        # Yritä ensin oikealle, sitten vasemmalle
        x = g.right() + 8
        if x + sw > sg.right():
            x = g.left() - sw - 8
        x = max(sg.left(), min(x, sg.right() - sw))
        y = max(sg.top(), min(g.top(), sg.bottom() - sh))
        self.settings.move(x, y)
        self.settings.setFixedHeight(min(sh, sg.height() - 20))

    # ── Buffer-toiminnot ──────────────────────────────────────────────────────
    def _delete_image(self, i):
        self.buffer.remove(i); self.strip.refresh(self.buffer)
        if not len(self.buffer): self.strip.hide()
        self._update_ui(); self._toast(f"Kuva #{i+1} poistettu")

    def _clear(self):
        if not len(self.buffer): return
        r = QMessageBox.question(self,"Tyhjennä",f"Poistetaanko {len(self.buffer)} kuvaa?",
                                 QMessageBox.Yes|QMessageBox.No)
        if r == QMessageBox.Yes:
            self.buffer.clear(); self.strip.hide(); self.settings.hide()
            self.toolbar.btn_settings.setChecked(False)
            self._update_ui(); self._toast("Puskuri tyhjennetty")

    def _reset_buffer(self):
        if not len(self.buffer): return
        self.buffer.clear(); self.strip.hide()
        self._update_ui(); self._toast("Puskuri nollattu")

    # ── Tuonti ────────────────────────────────────────────────────────────────
    def _import_images(self):
        paths, _ = QFileDialog.getOpenFileNames(
            self, "Tuo kuvia puskuriin", os.path.expanduser("~"),
            "Kuvat (*.png *.jpg *.jpeg *.webp *.bmp *.gif *.tiff)")
        if paths: self._load_paths(paths)

    def _drop_images(self, paths):
        self._load_paths(paths)

    def _load_paths(self, paths):
        s = self.settings
        added = 0
        for path in paths:
            if os.path.splitext(path)[1].lower() not in _DROP_EXTS:
                continue
            if len(self.buffer) >= s.spin_img.value():
                self._toast(f"Puskuri täynnä ({s.spin_img.value()} kuvaa)"); break
            px = QPixmap(path)
            if px.isNull(): continue
            if self.buffer.total_mb() + px.width()*px.height()*4/1024/1024 > s.spin_mb.value():
                self._toast(f"Muistiraja ({s.spin_mb.value()} MB) täynnä"); break
            self.buffer.add(px, px.width(), px.height(), s.img_fmt, s.quality)
            added += 1
        if added:
            self._update_ui()
            self._toast(f"✓  {added} kuva{'a' if added!=1 else ''} tuotu")

    # ── Vienti ────────────────────────────────────────────────────────────────
    def _export(self):
        if not len(self.buffer): return
        self.settings.hide(); self.toolbar.btn_settings.setChecked(False)
        if self.settings.pdf_fmt == "pdf": self._export_pdf()
        else: self._export_imgs()

    def _export_pdf(self):
        if not HAS_PDF:
            QMessageBox.warning(self,"Puuttuva kirjasto","pip install reportlab Pillow"); return
        dlg = PDFBumperDialog(self.recents, self.settings.filename, self)
        g = self.geometry(); dlg.move(g.x()+20, g.y()+g.height()+8)
        choice = dlg.exec()
        if choice is None: return
        if choice == "__new__":
            path = self._resolve_path()
            if not path: return
            self._write_pdf(path)
        else:
            self._append_pdf(choice)

    def _auto_export(self):
        if not HAS_PDF or not len(self.buffer): return
        if self.settings.auto_last:
            items = self.recents.valid_items()
            if items: self._append_pdf(items[0]["path"]); return
        self._write_pdf(self._resolve_path(auto=True))

    def _resolve_path(self, auto=False) -> str:
        name = self._make_filename() + ".pdf"
        folder = self.settings.default_folder if self.settings.use_folder else None
        if folder: return os.path.join(folder, name)
        if auto:
            desk = os.path.join(os.path.expanduser("~"), "Desktop")
            if not os.path.isdir(desk): desk = os.path.expanduser("~")
            return os.path.join(desk, name)
        recents = self.recents.valid_items()
        start = os.path.dirname(recents[0]["path"]) if recents else os.path.expanduser("~")
        path, _ = QFileDialog.getSaveFileName(self,"Tallenna PDF",
                                               os.path.join(start, name), "PDF (*.pdf)")
        return path

    def _make_filename(self) -> str:
        if not self.settings.auto_name:
            name = self.settings.filename
        else:
            tpl = self.settings.name_template
            n   = self.settings.filename
            now = datetime.now()
            name = (tpl.replace("{name}", n)
                       .replace("{date}", now.strftime("%Y-%m-%d"))
                       .replace("{time}", now.strftime("%H%M"))
                       .replace("{n}",    str(len(self.buffer))))
        return re.sub(r'[/\\:*?"<>|]', '_', name).strip(' .')[:120] or "kaappaukset"

    def _write_pdf(self, path: str):
        if not path: return
        try:
            c = rl_canvas.Canvas(path)
            total = len(self.buffer)
            for i, entry in enumerate(self.buffer.items):
                self._pdf_page(c, entry, i, total)
            c.save()
            pages = total
            self.recents.record(path, pages, privacy=self.settings.no_history)
            self._toast(f"✓  {os.path.basename(path)}  ({pages} s.)")
            self._after_export()
        except Exception as e:
            QMessageBox.critical(self,"Virhe",str(e))

    def _append_pdf(self, existing: str):
        if not HAS_PYPDF:
            QMessageBox.warning(self,"Puuttuva kirjasto","pip install pypdf"); return
        tmp_path = None
        try:
            with tempfile.NamedTemporaryFile(suffix=".pdf", delete=False) as tmp:
                tmp_path = tmp.name
            c = rl_canvas.Canvas(tmp_path)
            total = len(self.buffer)
            for i, entry in enumerate(self.buffer.items):
                self._pdf_page(c, entry, i, total)
            c.save()

            writer = PdfWriter()
            with open(existing, "rb") as f:
                old = PdfReader(f); old_n = len(old.pages)
                for pg in old.pages: writer.add_page(pg)
            with open(tmp_path, "rb") as f:
                for pg in PdfReader(f).pages: writer.add_page(pg)
            with open(existing, "wb") as f: writer.write(f)

            secure_delete(tmp_path); tmp_path = None
            total_p = old_n + total
            self.recents.record(existing, total_p, privacy=self.settings.no_history)
            self._toast(f"✓  +{total} sivua  →  {os.path.basename(existing)}  ({total_p} s.)")
            self._after_export()
        except Exception as e:
            QMessageBox.critical(self,"Virhe",str(e))
            if tmp_path: secure_delete(tmp_path)

    def _pdf_page(self, canvas, entry, index, total):
        raw = bytes(entry["data"])
        img = PilImage.open(io.BytesIO(raw))
        w_px, h_px = img.size
        w_pt, h_pt = w_px*72/96, h_px*72/96
        canvas.setPageSize((w_pt, h_pt))
        canvas.drawImage(ImageReader(img), 0, 0, w_pt, h_pt)

        # Sivunumero
        if self.settings.pdf_pagenums:
            canvas.setFont("Helvetica-Bold", 9)
            canvas.setFillColorRGB(1,1,1,0.7)
            lbl = f" {index+1} / {total} "
            canvas.drawString(w_pt-50, h_pt-14, lbl)

        # Metatieto footer
        canvas.setFont("Helvetica", 7); canvas.setFillColorRGB(.5,.5,.6)
        canvas.drawString(4, 4,
            f"{entry['time'].strftime('%d.%m.%Y %H:%M:%S')}  {w_px}×{h_px} px  [{entry['fmt']}]")
        canvas.showPage()

        # OCR-tekstisivu (jos käytössä)
        if self.settings.pdf_ocr:
            try:
                text = pytesseract.image_to_string(img, lang="fin+eng")
                if text.strip():
                    canvas.setPageSize((w_pt, max(h_pt*0.3, 100)))
                    canvas.setFont("Helvetica", 8); canvas.setFillColorRGB(.7,.7,.8)
                    canvas.drawString(10, canvas._pagesize[1]-14, f"OCR — kuva {index+1}")
                    canvas.setFont("Helvetica", 7); canvas.setFillColorRGB(.8,.8,.9)
                    y = canvas._pagesize[1] - 28
                    for line in text.split("\n")[:30]:
                        if y < 10: break
                        canvas.drawString(10, y, line[:100]); y -= 10
                    canvas.showPage()
            except Exception: pass

    def _export_imgs(self):
        folder = self.settings.default_folder
        if not folder:
            folder = QFileDialog.getExistingDirectory(self,"Valitse kansio")
        if not folder: return
        name = self._make_filename()
        qt_fmt = {"PNG":"PNG","JPEG":"JPEG","WebP":"WEBP"}.get(self.settings.img_fmt,"PNG")
        ext    = {"PNG":".png","JPEG":".jpg","WebP":".webp"}.get(self.settings.img_fmt,".png")
        for i, entry in enumerate(self.buffer.items):
            entry["pixmap"].save(os.path.join(folder, f"{name}_{str(i+1).zfill(2)}{ext}"), qt_fmt)
        self._toast(f"✓  {len(self.buffer)} kuvaa tallennettu")
        self._after_export()

    def _after_export(self):
        act = self.settings.after_export
        if act == "keep": return
        if act == "ask":
            r = QMessageBox.question(self,"Viennin jälkeen","Tyhjennetäänkö puskuri?",
                                     QMessageBox.Yes|QMessageBox.No)
            if r != QMessageBox.Yes: return
        self.buffer.clear(); self.strip.hide(); self._update_ui()

    # ── UI-päivitys ───────────────────────────────────────────────────────────
    def _update_ui(self):
        n, mi, mm = len(self.buffer), self.settings.max_images, self.settings.max_mb
        pct = max(n/mi, self.buffer.total_mb()/mm) if n else 0
        self.toolbar.update_counter(n, mi, pct)
        self.settings.update_buttons(n > 0)

    # ── Toast ─────────────────────────────────────────────────────────────────
    def _toast(self, msg):
        self._toast_lbl.setText(msg); self._toast_lbl.adjustSize()
        self._pos_toast(); self._toast_lbl.show(); self._toast_lbl.raise_()
        self._toast_timer.start(2800)

    def _pos_toast(self):
        lw, lh = self._toast_lbl.width(), self._toast_lbl.height()
        self._toast_lbl.move((self.width()-lw)//2, self.height()-lh-12)

    # ── Asetustiedosto ────────────────────────────────────────────────────────
    def _save_settings(self):
        data = self.settings.to_dict()
        data["window"] = {"x":self.x(),"y":self.y(),"w":self.width(),"h":self.height()}
        try:
            with open(SETTINGS_PATH,"w",encoding="utf-8") as f: json.dump(data,f,indent=2)
        except OSError: pass

    def _load_settings(self):
        try:
            with open(SETTINGS_PATH,encoding="utf-8") as f: data = json.load(f)
        except: data = {}
        self.settings.from_dict(data)
        win = data.get("window",{})
        sg  = QApplication.primaryScreen().availableGeometry()
        x = max(0, min(win.get("x",120), sg.width()-100))
        y = max(0, min(win.get("y",100), sg.height()-60))
        self.resize(win.get("w",520), win.get("h",TOOLBAR_H+340))
        self.move(x, y)

    # ── Tapahtumat ────────────────────────────────────────────────────────────
    def closeEvent(self, e):
        self.settings.close(); self._save_settings(); e.accept()

    def keyPressEvent(self, e):
        k, mod = e.key(), e.modifiers()
        if k == Qt.Key_Space:                            self._capture()
        elif k == Qt.Key_S and mod==Qt.ControlModifier:  self._export()
        elif k == Qt.Key_F:                              self._toggle_freeze()
        elif k == Qt.Key_Z and HAS_WIN32:                self._start_autosnap()
        elif k == Qt.Key_Escape:
            self.settings.hide(); self.toolbar.btn_settings.setChecked(False)
            self._save_settings(); self.hide()


# ── Käynnistys ────────────────────────────────────────────────────────────────
_MUTEX_NAME = "Local\\ScreenBox_SingleInstance"

def _ensure_single_instance():
    mutex = ctypes.windll.kernel32.CreateMutexW(None, True, _MUTEX_NAME)
    if ctypes.windll.kernel32.GetLastError() == 183:  # ERROR_ALREADY_EXISTS
        sys.exit(0)
    return mutex  # pidä viite hengissä koko prosessin ajan

def main():
    _mutex = _ensure_single_instance()
    QApplication.setAttribute(Qt.AA_EnableHighDpiScaling)
    QApplication.setAttribute(Qt.AA_UseHighDpiPixmaps)
    app = QApplication(sys.argv)
    app.setStyle("Fusion")
    app.setQuitOnLastWindowClosed(False)   # system tray pitää ohjelman hengissä

    pal = QPalette()
    for role, color in [
        (QPalette.Window,        QColor(20,22,38)),
        (QPalette.WindowText,    QColor(220,220,220)),
        (QPalette.Base,          QColor(26,28,46)),
        (QPalette.AlternateBase, QColor(30,32,52)),
        (QPalette.Text,          QColor(220,220,220)),
        (QPalette.Button,        QColor(30,32,52)),
        (QPalette.ButtonText,    QColor(220,220,220)),
        (QPalette.Highlight,     QColor(66,133,244)),
        (QPalette.HighlightedText, QColor(255,255,255)),
    ]: pal.setColor(role, color)
    app.setPalette(pal)

    win = ScreenBox(); win.show()
    app.aboutToQuit.connect(win._save_settings)
    sys.exit(app.exec_())


if __name__ == "__main__":
    main()
