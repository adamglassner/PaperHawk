<p align="center"><img src="assets/paperhawk-256.png" width="128" alt="PaperHawk icon"></p>

# PaperHawk

A free PDF viewer and editor for Windows from **Bytehawk Studio**, part of the Hawk suite. It does the job of Adobe Acrobat: read, search, comment on, fill in, sign, organize, combine, convert and protect PDFs. It uses Bytehawk's Hawkline look (the same left sidebar as Guardrail EHS, WillowWallet, NoteHawk and PlanHawk).

> **0.3.0:** edit the text already in a PDF, fillable forms, certificate signatures, signature requests, export to Word, Excel and PowerPoint, compare, measure, accessibility check, translate and scanning.

## What it does

- **Open** PDFs with Open file (Ctrl+O), by dropping them on the window, from Explorer, or from the recent files list. Password-protected PDFs ask for the password.
- **Read:** thumbnails, bookmarks, zoom from 25% to 400% (fit width Ctrl+2, fit page Ctrl+0, actual size Ctrl+1, Ctrl+mouse wheel), one or two pages, rotate the view, hand tool (H).
- **Find** (Ctrl+F), with every match highlighted and listed.
- **Select and copy** text; highlight, underline or strike it through.
- **Comment:** sticky notes, highlights, drawings and boxes, saved as standard PDF comments.
- **Fill & Sign:** text, dates, check marks and your saved signature or initials (typed or drawn).
- **Edit:** change the text already in a PDF (it rewraps in a matching font), find and replace, text boxes, pictures, watermarks, page numbers, headers and footers, document properties.
- **Forms:** fill in a PDF's form fields on the page; turn any PDF into a fillable form (fields found automatically or placed by hand); flatten.
- **Certificates:** sign with a digital ID (make one, import a .pfx, or use one from Windows), each signature added without breaking earlier ones; check who signed and whether the PDF changed since.
- **Request e-signatures:** signers in order, their fields on the pages, an email from your email app with the PDF attached, and tracking as signed copies come back.
- **Compare** two versions word by word, with a marked copy and visual differences; **measure** distances, perimeters and areas at a scale.
- **Accessibility check** with fixes, including autotagging; **translate** a PDF and keep its layout (MyMemory, LibreTranslate, DeepL or Microsoft Translator).
- **Organize pages:** rotate, move, delete, insert, extract and split.
- **Combine** PDFs and pictures; **create** PDFs from pictures, text, the clipboard or blank pages.
- **Export** to Word, Excel, PowerPoint, PNG, JPEG, text or a web page; **compress**; **protect** with a password; **redact** (by hand, by search, or whole pages); remove hidden information.
- **Scan** from a scanner, and **recognize text** with the OCR built into Windows, including Make searchable.
- **Read aloud** with Windows voices, and **print**.
- **Undo** everything until you save. Light and dark mode, with pages kept white like paper in both.

## Planned

- Create PDFs from Word, Excel and PowerPoint files and web pages; a PaperHawk printer for any app
- Attachments and layers panels

## Run it

- **Installer:** `PaperHawk-<version>-Setup.exe` from Releases (or through the Bytehawk Studio Launcher).
- **From source:** install the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0), then double-click `run.bat`.
- **Build the exe, zip and installer:** `.\build.ps1` (needs Inno Setup 6: `winget install JRSoftware.InnoSetup`).

## Project layout

| Path | What |
|---|---|
| `src/PaperHawk.Desktop` | WPF (.NET 8) app |
| `src/PaperHawk.Desktop/Models/ModuleCatalog.cs` | every sidebar section and its planned features |
| `src/PaperHawk.Desktop/Views/ViewerView.cs` | the PDF viewer |
| `src/PaperHawk.Desktop/Views/ViewerView.Features.cs` | form fields on the page, text editing, measuring, field placement, signatures and tags panels |
| `src/PaperHawk.Desktop/Services/PdfEngine.cs`, `PdfFile.*.cs` | pdfium (called directly): drawing, text, unlocking, editing text objects, pictures, tagging, finding form fields |
| `src/PaperHawk.Desktop/Services/PdfForms.cs` | form fields (PDFsharp): read, add, fill in with appearances, remove |
| `src/PaperHawk.Desktop/Services/PdfSigning.cs` | certificate signatures written as incremental updates, and checking them |
| `src/PaperHawk.Desktop/Services/OfficeExport.cs` | Word, Excel and PowerPoint files written directly |
| `src/PaperHawk.Desktop/Services/PdfOps.cs` | every change to a PDF (PDFsharp): pages, comments, drawing, passwords, compression |
| `src/PaperHawk.Desktop/Services/PdfSession.cs` | an open PDF: undo, redo, saving |
| `tools/make_icon.py` | draws the app icon |
| `tools/make_icon_font.py` | builds the icon font from Fluent UI System Icons (MIT) |
| `installer/PaperHawk.iss` | Inno Setup installer |

Releasing: bump `<Version>` in the .csproj and push to `main`; CI builds, self-tests, test-installs and publishes the GitHub Release.

© 2026 Bytehawk Studio. MIT License.
