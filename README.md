# NetPilot

โปรแกรม tray สำหรับ Windows 11 ใช้เลือกว่าจะให้อินเทอร์เน็ตออกทาง network adapter ตัวไหน (Wi-Fi ในตัว, USB Wi-Fi, LAN)

NetPilot เปลี่ยนแค่ **interface metric** (IPv4 + IPv6) ไม่ disable adapter ใดเลย ตัวที่ไม่ได้เลือกยังต่ออยู่เป็นตัวสำรอง

## ดาวน์โหลดและติดตั้ง

เลือกไฟล์จากหน้า [Releases](../../releases)

| ไฟล์ | เหมาะกับ |
|---|---|
| `NetPilot-x.y.z-Setup.exe` | ใช้ประจำ ติดตั้งลง Program Files เปิดพร้อม Windows ได้ ถอนได้จาก Settings ไม่ต้องลง .NET |
| `NetPilot-x.y.z-Portable.zip` | ไม่ติดตั้ง แตก zip แล้วเปิด `NetPilot.exe` ไม่ต้องลง .NET |
| `NetPilot-x.y.z-Portable-Small.zip` | เหมือนข้างบนแต่ไฟล์เล็ก ต้องมี .NET 8 Desktop Runtime |

- **อัปเดต**: เปิด Setup รุ่นใหม่ทับได้เลย การตั้งค่าเดิมยังอยู่
- **ติดตั้งแบบไม่ถาม**: `NetPilot-x.y.z-Setup.exe --install --quiet` (เพิ่ม `--startup` เพื่อเปิดพร้อม Windows)
- **Portable** เก็บการตั้งค่าและ log ในโฟลเดอร์ `data` ข้างโปรแกรม ก่อนลบโฟลเดอร์ทิ้ง ให้กด "คืนค่าเดิม" แล้วออกจากโปรแกรม
- ไฟล์ยังไม่ได้เซ็นดิจิทัล Windows SmartScreen อาจเตือนตอนเปิดครั้งแรก ตรวจไฟล์ได้จาก `SHA256SUMS.txt`

## Build

ต้องมี .NET 8 SDK: `winget install Microsoft.DotNet.SDK.8`

```powershell
.\build.ps1                  # รัน test แล้วได้ dist\NetPilot.exe (~9 MB ต้องมี .NET 8 Desktop Runtime)
.\build.ps1 -SelfContained   # รวม runtime ในไฟล์ ใช้กับเครื่องที่ไม่มี .NET ได้ (ไฟล์ใหญ่ขึ้นมาก)
.\build.ps1 -SkipTests
.\release.ps1                # สร้างไฟล์สำหรับ Releases ทั้งหมดใน release\
```

ถ้า PowerShell ไม่ยอมรันสคริปต์: `powershell -ExecutionPolicy Bypass -File .\build.ps1`

## ใช้งาน

เปิด `dist\NetPilot.exe` (ขอสิทธิ์ admin เพราะการตั้ง metric ต้องใช้)

| ทำอะไร | ผล |
|---|---|
| คลิกซ้ายที่ไอคอน tray | flyout เลือก adapter / เปิด Auto mode |
| คลิกขวา | เปิดหน้าหลัก, Auto mode, คืนค่า metric, เปิดพร้อม Windows, ออก |
| เปิด exe ซ้ำ | เรียกหน้าหลักของตัวที่รันอยู่ |

ครั้งแรก NetPilot จะยังไม่แตะ metric จนกว่าจะเลือก adapter หรือเปิด Auto mode

**เปิดพร้อม Windows** จะคัดลอก exe ไปที่ `C:\Program Files\NetPilot` แล้วสร้าง scheduled task ชื่อ `NetPilot` (Run with highest privileges) ที่ต้องอยู่ใน Program Files เพราะ task สิทธิ์สูงที่ชี้ไปโฟลเดอร์ที่ใครก็เขียนได้ จะเปิดช่องให้โปรแกรมอื่นสลับไฟล์แล้วได้สิทธิ์ admin ถ้า build ใหม่ ให้ปิดโปรแกรม เปิด exe ตัวใหม่ แล้วปิด/เปิดสวิตช์นี้อีกครั้ง

### Auto mode

1. LAN ที่ออกอินเทอร์เน็ตได้มาก่อนเสมอ
2. ถ้าไม่มี LAN ใช้ Wi-Fi ที่คะแนนสูงสุด คะแนนมีหน่วยเทียบเท่า dB: เริ่มจาก RSSI แล้วบวก/ลบตาม link speed (±6), latency (สูงสุด −10) และ packet loss (สูงสุด −25)
3. สลับเมื่ออีกตัวดีกว่า ≥ 6 dB ต่อเนื่อง 15 วินาที (ปรับได้)
4. adapter หลุด: สลับทันทีจาก event ของ Windows / ping ไม่ผ่าน 3 ครั้งติด: สลับเมื่อมีตัวอื่นที่ ping ผ่าน ตอนอยู่ใน tray จะ ping ทุก 15 วินาที จึงอาจใช้เวลาถึงราว 20 วินาทีกว่าจะรู้ว่าเน็ตตายทั้งที่ Wi-Fi ยังต่ออยู่

การเชื่อมต่อที่เปิดค้างไว้ (เช่น ดาวน์โหลด, วิดีโอคอล) จะอยู่บน adapter เดิมจนกว่าจะต่อใหม่ มีแต่การเชื่อมต่อใหม่ที่ไปตัวใหม่ ในบางเครื่องที่มีโปรแกรมกรอง network การเชื่อมต่อเดิมอาจค้างหลังสลับ ให้โหลดหน้าใหม่หรือต่อใหม่

### ทดสอบความเร็ว

ปุ่ม "ทดสอบความเร็ว" ในการ์ดของแต่ละ adapter วัดดาวน์โหลดและอัปโหลดอย่างละ 7 วินาทีพร้อมกราฟสด โดย traffic ของการทดสอบออกทาง adapter นั้นเสมอ แม้ไม่ใช่ตัวที่ใช้งานอยู่ จึงเทียบสองตัวได้โดยไม่ต้องสลับ

- เชื่อมต่อกับเซิร์ฟเวอร์ของ Cloudflare (`speed.cloudflare.com`) เฉพาะตอนกดทดสอบ ถ้า Cloudflare ปฏิเสธเพราะทดสอบถี่เกินไป จะใช้เซิร์ฟเวอร์ของ Apple (`mensura.cdn-apple.com`) แทนชั่วคราว ชื่อเซิร์ฟเวอร์แสดงอยู่ในผลทดสอบ
- ใช้ดาต้าตามความเร็วเน็ต เช่น 300 Mbps ทั้งขาขึ้นและลง ใช้ราว 525 MB ระวังเมื่อใช้ hotspot มือถือ
- ถ้าทุกเซิร์ฟเวอร์ปฏิเสธ ปุ่มจะปิดไว้และนับถอยหลังจนกว่าจะทดสอบใหม่ได้
- ระหว่างทดสอบจะหยุด ping ชั่วคราว เพื่อไม่ให้ Auto mode สลับเพราะเน็ตถูกใช้เต็ม

### เปรียบเทียบ

แท็บ "เปรียบเทียบ" เลือก 2 adapter แล้วบอกว่าตัวไหนดีกว่าและเพราะอะไร ปุ่ม "ทดสอบทั้งคู่" วัดความเร็วทีละตัว (ราว 30 วินาที) ก่อนทดสอบผลจะเป็นแบบเบื้องต้น ถ้าสองตัววัดจากคนละเซิร์ฟเวอร์ จะไม่นำความเร็วมาเทียบ

น้ำหนัก: ดาวน์โหลด 35, ping 20, อัปโหลด 15, packet loss 15, jitter 10, สัญญาณ 5 (ถ้ายังไม่ได้ทดสอบความเร็ว ใช้ความเร็วลิงก์ 25 แทน) ค่าที่ไม่มีทั้งสองฝั่งจะไม่ถูกนำมาคิด

### จำลองสัญญาณ

แท็บ "จำลองสัญญาณ" เป็นห้อง 3D ให้วาง AP (ตัวกระจายสัญญาณ), client, กำแพง และสิ่งกีดขวาง แล้วดูความแรงสัญญาณเป็นสีบนพื้น

- ลากสิ่งของเพื่อย้าย ลากที่ว่าง (หรือคลิกขวาลาก) เพื่อหมุน ล้อเมาส์เพื่อซูม กำแพงต้องคลิกเลือกก่อนจึงลากได้
- คีย์บอร์ด: ลูกศรย้ายสิ่งที่เลือก, Delete ลบ, Ctrl+Z ย้อนกลับ, Esc ยกเลิก
- คลิกที่ว่างเพื่อปรับขนาดห้อง คลิกสิ่งของเพื่อปรับวัสดุ ขนาด ความสูง หรือกำลังส่ง
- "ปรับให้ตรงค่าจริง" ปรับกำลังส่งของ AP ให้ผลที่ตำแหน่ง client ตรงกับสัญญาณ Wi-Fi ที่วัดได้ตอนนี้ ต้องวางตำแหน่งตามจริงเอง โปรแกรมหาตำแหน่ง AP ให้ไม่ได้
- เป็นค่าประมาณจากระยะทางและวัสดุที่ขวางแนวตรง ไม่รวมสัญญาณสะท้อน คลื่นรบกวน และทิศทางเสาอากาศ

### คัดลอก profile Wi-Fi

แท็บ "เครือข่าย Wi-Fi" คัดลอก profile ข้าม adapter ได้โดยรหัสคงการเข้ารหัสของ Windows ไว้ตลอด ไม่เขียนลงไฟล์หรือ log ไม่ทับ profile ชื่อเดิมที่มีอยู่ เครือข่ายองค์กร (802.1X) อาจต้องใส่ชื่อผู้ใช้/รหัสผ่านใหม่

## คืนค่า metric

- ปุ่ม **คืนค่าเดิม** ในหน้าหลัก หรือ **คืนค่า metric** ในเมนู tray
- คำสั่ง: `NetPilot.exe --reset`
- ด้วยตัวเอง (PowerShell แบบ admin):
  ```powershell
  Get-NetAdapter -Physical | Set-NetIPInterface -AutomaticMetric Enabled
  ```

การกด "ออก" **ไม่** คืนค่า metric แต่ค่าที่ NetPilot ตั้งไม่ถูกเขียนถาวร เมื่อ restart เครื่อง Windows จะกลับไปใช้ค่าอัตโนมัติเอง (NetPilot จะตั้งให้ใหม่ถ้าเปิดพร้อม Windows)

ตรวจว่า traffic ออกทางไหน: `Find-NetRoute -RemoteIPAddress 1.1.1.1`

## ถอนการติดตั้ง

Settings > Apps > Installed apps > NetPilot > Uninstall หรือ `NetPilot.exe --uninstall` (เพิ่ม `--quiet` เพื่อไม่ถาม และเก็บการตั้งค่าไว้)

ลำดับ: ปิดตัวที่รันอยู่ → คืน metric เป็นอัตโนมัติ → ลบ scheduled task, shortcut และ `C:\Program Files\NetPilot`

## ไฟล์ของโปรแกรม

- การตั้งค่า: `%AppData%\NetPilot\settings.json`
- log: `%AppData%\NetPilot\logs` (สองไฟล์ รวมไม่เกิน 1 MB)

## แก้ปัญหา

- **ไม่เห็น SSID**: Windows 11 รุ่นใหม่ซ่อน SSID เมื่อปิด location เปิดที่ Settings > Privacy & security > Location
- **ไม่มี notification**: เช็ก Settings > System > Notifications
- **ใช้ VPN อยู่**: ป้าย "ใช้งานอยู่" หมายถึง adapter จริงที่อยู่ใต้ VPN NetPilot ไม่แก้ metric ของ VPN, Tailscale หรือ adapter เสมือน

## โครงสร้างโค้ด

```
src/NetPilot/Native   P/Invoke: wlanapi.dll, iphlpapi.dll (metric, route, ICMP แบบ bind source)
src/NetPilot/Core     สแกน adapter, loop หลัก, Auto mode, metric, settings, log, ติดตั้ง/ถอน
src/NetPilot/UI       tray, flyout, หน้าหลัก, ภาษา
tests/NetPilot.Tests  unit test ของ logic ล้วน
```
