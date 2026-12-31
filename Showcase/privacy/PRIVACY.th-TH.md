<p align="center">
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.en-US.md">English</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.zh-CN.md">简体中文</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.zh-TW.md">繁體中文</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.ja-JP.md">日本語</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.ko-KR.md">한국어</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.de-DE.md">Deutsch</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.fr-FR.md">Français</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.es-ES.md">Español</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.pt-BR.md">Português (Brasil)</a><br>
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.ru-RU.md">Русский</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.pl-PL.md">Polski</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.it-IT.md">Italiano</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.tr-TR.md">Türkçe</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.vi-VN.md">Tiếng Việt</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.id-ID.md">Bahasa Indonesia</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.th-TH.md"><strong>ไทย</strong></a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.ms-MY.md">Bahasa Melayu</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.fil-PH.md">Filipino</a>
</p>

# ประกาศความเป็นส่วนตัวของ TileWall

TileWall เป็นตัวเรียกใช้ไทล์บนเดสก์ท็อป Windows แบบฟรีและโอเพนซอร์สที่ทำงานบนเครื่องของคุณโดยตรง ไม่ต้องสมัครบัญชีหรือลงชื่อเข้าใช้ ไม่มีโฆษณาและไม่มีการเก็บข้อมูลวิเคราะห์ (Telemetry) และจะไม่อัปโหลดข้อมูลส่วนตัวของคุณไปยังผู้พัฒนา

## 1. ข้อมูลบนเครื่อง (เก็บในหน่วยความจำเท่านั้น / เก็บในดิสก์เครื่องเท่านั้น)

- **เก็บไว้ในหน่วยความจำเท่านั้น — ไม่บันทึกลงดิสก์ ไม่เขียนลงบันทึก (Log) และไม่อัปโหลด:**
  - ข้อความแจ้งเตือนและป้ายจุดแจ้งเตือนของแอปเมื่อคุณเปิดใช้ **เชื่อมต่อการแจ้งเตือนระบบ** (อ่านอย่างเดียวเฉพาะขณะที่ผนังไทล์แสดงอยู่)
  - เนื้อหาไลฟ์ไทล์ดั้งเดิมของ Windows เมื่อเปิดใช้ **เอฟเฟกต์สดของไทล์ Windows** (อ่านอย่างเดียวเฉพาะขณะที่ผนังไทล์แสดงอยู่)
  - ภาพพื้นหลังหน้าจอชั่วคราวสำหรับเอฟเฟกต์เบลอแบบ Acrylic (อาจมีภาพจากหน้าต่างอื่นปะปน ใช้เพื่อการแสดงผลสดเท่านั้น)
  - คำค้นหาเมืองในหน้าสภาพอากาศที่ยังไม่ได้ยืนยัน
- **บันทึกไว้บนดิสก์ในเครื่อง (`%LOCALAPPDATA%\TileWall`) เท่านั้น — ไม่ส่งไปยังผู้พัฒนา:**
  - เลย์เอาต์ผนังไทล์ กลุ่ม การตั้งค่า ถังขยะของไทล์ที่ถอดหมุด รูปภาพที่กำหนดเอง และแคชไอคอน
  - ข้อมูลแอปที่ติดตั้ง ทางลัดในเมนูเริ่มและเดสก์ท็อป เส้นทางไฟล์/โฟลเดอร์ รูปบัญชี Windows และประวัติการติดตั้งระบบ (สำหรับกลุ่ม **เมื่อสักครู่**) โดยแคชการนำเข้าอาจมี SID ของบัญชี Windows ปัจจุบันและเส้นทางในเครื่อง
  - เมืองสภาพอากาศที่คุณยืนยันด้วยตนเอง แคชพยากรณ์อากาศ และบันทึกการทำงานในเครื่อง (อาจมีเส้นทางไฟล์และรายละเอียดข้อผิดพลาด)

## 2. การเชื่อมต่อเครือข่ายและบริการภายนอก

- **ไม่มีการติดตามหรือเก็บข้อมูล:** ไม่มีโฆษณา การวิเคราะห์ หรือ Telemetry และไม่ส่งข้อมูลไปยังเซิร์ฟเวอร์ของผู้พัฒนา
- **การตรวจสอบอัปเดต (ปิดได้ในการตั้งค่า):** เมื่อเปิด **ตรวจสอบการปรับปรุงอัตโนมัติ** รุ่น Microsoft Store จะตรวจสอบผ่าน Windows `StoreContext` ส่วนรุ่นนอก Store (EXE / แบบพกพา) จะส่งคำขอ GET แบบไม่ระบุตัวตนและไม่ใช้คุกกี้ไปยัง GitHub API (`api.github.com/repos/GitRuozhi/TileWall/releases/latest` โดยส่งเฉพาะ `User-Agent: TileWall`) ไม่ส่งข้อมูลส่วนตัวหรือรหัสอุปกรณ์ และไม่ดาวน์โหลดหรือติดตั้งอัตโนมัติ จุดแจ้งเตือนอัปเดตระบบที่แถบด้านข้างอ่านเฉพาะสถานะ Windows Update บนเครื่อง
- **ข้อมูลภูมิศาสตร์และตำแหน่งที่ตั้ง:** TileWall **รับเฉพาะข้อมูลภูมิศาสตร์หรือตำแหน่งที่ผู้ใช้กรอกหรือเลือกเองเท่านั้น และจะไม่ดึงตำแหน่งของคุณโดยอัตโนมัติเด็ดขาด** (ไม่ใช้บริการตำแหน่งของ Windows และไม่เดาตำแหน่งจาก IP) เฉพาะเมื่อคุณเพิ่มและยืนยันไทล์สภาพอากาศด้วยตนเอง ระบบจึงจะส่งชื่อเมือง รหัสเขต หรือรหัสสถานีไปยังผู้ให้บริการสภาพอากาศที่เลือก (Visual Crossing Weather, UApiPro หรือ Deutscher Wetterdienst) ซึ่งผู้ให้บริการจะได้รับ IP ที่ใช้เชื่อมต่อ
- **การเปิดลิงก์โดยผู้ใช้และองค์ประกอบของ Microsoft:** การเชื่อมต่อภายนอกเกิดขึ้นเมื่อคุณคลิกไทล์เว็บหรือเส้นทางเครือข่าย ตัวติดตั้ง EXE จะดาวน์โหลด `.NET` และ `Windows App Runtime` จากเซิร์ฟเวอร์ทางการของ Microsoft เฉพาะเมื่อเครื่องยังไม่มี สำหรับองค์ประกอบ Microsoft WinUI ที่รวมอยู่ โปรดดู [ประกาศการเก็บข้อมูลของ WinUI](https://github.com/microsoft/microsoft-ui-xaml/blob/main/privacy.md)

## 3. การแชร์ การเก็บรักษา และการลบข้อมูล

- **การส่งออกและแชร์:** ไฟล์แพ็กเกจผนัง (ZIP) ที่คุณส่งออกอาจมีเส้นทางไฟล์ URL และรูปภาพที่กำหนดเองโดยไม่มีการเข้ารหัสเพิ่มเติม ทั้งนี้ระบบจะตัดข้อมูลตำแหน่งและแคชสภาพอากาศออกโดยอัตโนมัติ กรุณาตรวจสอบแพ็กเกจและไฟล์บันทึกก่อนแชร์
- **การเก็บรักษา:** ข้อมูลบนเครื่องเก็บอยู่ที่ `%LOCALAPPDATA%\TileWall` และจะยังคงอยู่หลังถอนการติดตั้งเพื่อให้กู้คืนได้เมื่อติดตั้งใหม่หรืออัปเกรด
- **การลบข้อมูลทั้งหมด:** คุณสามารถรีเซ็ตได้ในการตั้งค่า หรือปิด TileWall ให้สนิทแล้วลบโฟลเดอร์ `%LOCALAPPDATA%\TileWall` เพื่อล้างข้อมูลในเครื่องทั้งหมด สำเนาที่คุณส่งออกหรือแชร์ออกไปภายนอกต้องจัดการแยกต่างหาก
- **ติดต่อ:** อีเมล `ilygalley@outlook.com` · หน้าโปรเจกต์: https://github.com/GitRuozhi/TileWall · อัปเดตล่าสุด: 2026-12-31
