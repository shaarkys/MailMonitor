//! The application icon: an original vector design (a white envelope on a blue tile with a green "pulse" badge for active
//! monitoring). Variants: paused (grey badge with pause bars), unread (orange dot) and a number badge for the tray (red for
//! new, orange for unread messages). The digits are drawn as strokes, so no font is needed.
use crate::tray_indicator::{TrayBadge, TrayBadgeKind};
use tiny_skia::{
    Color, FillRule, GradientStop, LineCap, LineJoin, LinearGradient, Paint, Path, PathBuilder, Pixmap, Point, Rect, Shader,
    SpreadMode, Stroke, Transform,
};

/// Sizes of the executable and window icon (Windows picks the best match per DPI).
pub const ICO_SIZES: [u32; 6] = [16, 20, 24, 32, 48, 256];
/// Sizes of the tray icon (the notification area never needs more than 48 px).
pub const TRAY_SIZES: [u32; 5] = [16, 20, 24, 32, 48];

const CANVAS: f32 = 64.0;
type Rgb = (u8, u8, u8);
const TILE_TOP: Rgb = (0x2B, 0x88, 0xD8);
const TILE_BOTTOM: Rgb = (0x0F, 0x5B, 0xA8);
const FLAP: Rgb = TILE_BOTTOM;
const ACTIVE: Rgb = (0x10, 0x89, 0x0E);
const PAUSED: Rgb = (0x6E, 0x6E, 0x6E);
const UNREAD: Rgb = (0xF7, 0x63, 0x0C);
const NEW_BADGE: Rgb = (0xC4, 0x2B, 0x1C);
const UNREAD_BADGE: Rgb = (0xCA, 0x50, 0x10);
const WHITE: Rgb = (0xFF, 0xFF, 0xFF);

/// Which icon is drawn. A visible `badge` replaces the unread dot.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct IconVariant {
    pub paused: bool,
    pub unread: bool,
    pub badge: TrayBadge,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, thiserror::Error)]
pub enum IconError {
    #[error("An icon image needs 1 to 256 pixels.")]
    Size,
    #[error("An icon needs 1 to 16 sizes.")]
    SizeCount,
    #[error("The icon image cannot be encoded.")]
    Encoding,
}

/// `size` × `size` pixels as straight (not premultiplied) RGBA rows.
pub fn render_rgba(size: u32, variant: IconVariant) -> Result<Vec<u8>, IconError> {
    Ok(render(size, variant)?
        .pixels()
        .iter()
        .flat_map(|p| {
            let c = p.demultiply();
            [c.red(), c.green(), c.blue(), c.alpha()]
        })
        .collect())
}

pub fn render_png(size: u32, variant: IconVariant) -> Result<Vec<u8>, IconError> {
    render(size, variant)?.encode_png().map_err(|_| IconError::Encoding)
}

/// A Windows .ico file with one PNG-compressed 32-bit image per size.
pub fn create_ico(sizes: &[u32], variant: IconVariant) -> Result<Vec<u8>, IconError> {
    const HEADER_SIZE: usize = 6;
    const ENTRY_SIZE: usize = 16;
    if sizes.is_empty() || sizes.len() > 16 {
        return Err(IconError::SizeCount);
    }
    let images = sizes.iter().map(|size| render_png(*size, variant)).collect::<Result<Vec<_>, _>>()?;
    let mut ico = Vec::new();
    for value in [0, 1, images.len() as u16] {
        ico.extend(value.to_le_bytes()); // reserved, type icon, image count
    }
    let mut offset = HEADER_SIZE + ENTRY_SIZE * images.len();
    for (size, image) in sizes.iter().zip(&images) {
        let side = u8::try_from(*size).unwrap_or(0); // 0 means 256
        ico.extend([side, side, 0, 0]); // no palette, reserved
        ico.extend(1u16.to_le_bytes()); // colour planes
        ico.extend(32u16.to_le_bytes()); // bits per pixel
        ico.extend((image.len() as u32).to_le_bytes());
        ico.extend((offset as u32).to_le_bytes());
        offset += image.len();
    }
    ico.extend(images.concat());
    Ok(ico)
}

fn render(size: u32, variant: IconVariant) -> Result<Pixmap, IconError> {
    if !(1..=256).contains(&size) {
        return Err(IconError::Size);
    }
    let pixmap = Pixmap::new(size, size).ok_or(IconError::Size)?;
    let mut canvas = Drawing { pixmap, transform: Transform::from_scale(size as f32 / CANVAS, size as f32 / CANVAS) };
    canvas.draw(variant, size);
    Ok(canvas.pixmap)
}

/// Draws in the coordinates of the 64 × 64 canvas.
struct Drawing {
    pixmap: Pixmap,
    transform: Transform,
}

impl Drawing {
    fn draw(&mut self, variant: IconVariant, pixel_size: u32) {
        let tile = rounded_rect(2.0, 2.0, 60.0, 60.0, 13.0);
        let gradient = LinearGradient::new(
            Point::from_xy(0.0, 2.0),
            Point::from_xy(0.0, 62.0),
            vec![GradientStop::new(0.0, color(TILE_TOP)), GradientStop::new(1.0, color(TILE_BOTTOM))],
            SpreadMode::Pad,
            Transform::identity(),
        );
        self.fill_shader(&tile, gradient.unwrap_or(Shader::SolidColor(color(TILE_TOP))));

        // Envelope with its flap
        self.fill(&rounded_rect(10.0, 17.0, 42.0, 29.0, 3.5), WHITE);
        self.stroke(&polyline(&[(12.5, 20.0), (31.0, 33.5), (49.5, 20.0)]), FLAP, 3.5);

        // Monitoring badge: pulse line (active) or pause bars (paused)
        self.rimmed(&circle(47.0, 46.0, 13.5), if variant.paused { PAUSED } else { ACTIVE }, 3.0);
        if variant.paused {
            self.fill(&rounded_rect(41.5, 40.0, 3.8, 12.0, 1.0), WHITE);
            self.fill(&rounded_rect(48.7, 40.0, 3.8, 12.0, 1.0), WHITE);
        } else {
            let pulse = [(38.0, 46.5), (42.0, 46.5), (44.5, 40.5), (48.5, 52.5), (51.0, 46.5), (56.0, 46.5)];
            self.stroke(&polyline(&pulse), WHITE, 2.8);
        }

        if variant.badge.is_visible() {
            self.number_badge(&variant.badge.text_for(pixel_size), variant.badge.kind);
        } else if variant.unread {
            self.rimmed(&circle(51.0, 13.0, 9.5), UNREAD, 3.0);
        }
    }

    /// A white-rimmed pill in the top-right corner with the count in bold white digits. It is large on purpose: the
    /// notification area shows the icon at 16 to 24 pixels, where only a big number stays legible.
    fn number_badge(&mut self, text: &str, kind: TrayBadgeKind) {
        const HEIGHT: f32 = 38.0;
        const RIGHT: f32 = 63.5;
        const TOP: f32 = 0.5;
        let glyph_height: f32 = match text.len() {
            1 => 26.0,
            2 => 23.0,
            _ => 18.0,
        };
        let glyph_width = glyph_height * 0.74;
        let thickness = glyph_height * 0.24;
        let gap = glyph_height * 0.1;
        let count = text.len() as f32;
        let text_width = count * glyph_width + (count - 1.0) * gap;
        let width = (text_width + 12.0).clamp(HEIGHT, 63.0);
        let pill = rounded_rect(RIGHT - width, TOP, width, HEIGHT, HEIGHT / 2.0);
        self.rimmed(&pill, if kind == TrayBadgeKind::New { NEW_BADGE } else { UNREAD_BADGE }, 2.5);

        let mut x = RIGHT - width / 2.0 - text_width / 2.0;
        let y = TOP + HEIGHT / 2.0 - glyph_height / 2.0;
        for character in text.chars() {
            let cell = Cell {
                x: x + thickness / 2.0,
                y: y + thickness / 2.0,
                width: glyph_width - thickness,
                height: glyph_height - thickness,
            };
            if let Some(path) = cell.glyph(character) {
                self.stroke(&path, WHITE, thickness);
            }
            x += glyph_width + gap;
        }
    }

    fn fill(&mut self, path: &Path, rgb: Rgb) {
        self.fill_shader(path, Shader::SolidColor(color(rgb)));
    }

    fn fill_shader(&mut self, path: &Path, shader: Shader<'_>) {
        let paint = Paint { shader, anti_alias: true, ..Paint::default() };
        self.pixmap.fill_path(path, &paint, FillRule::Winding, self.transform, None);
    }

    fn stroke(&mut self, path: &Path, rgb: Rgb, width: f32) {
        let paint = Paint { shader: Shader::SolidColor(color(rgb)), anti_alias: true, ..Paint::default() };
        let stroke = Stroke { width, line_cap: LineCap::Round, line_join: LineJoin::Round, ..Stroke::default() };
        self.pixmap.stroke_path(path, &paint, &stroke, self.transform, None);
    }

    fn rimmed(&mut self, path: &Path, rgb: Rgb, rim: f32) {
        self.fill(path, rgb);
        self.stroke(path, WHITE, rim);
    }
}

/// The centre lines of a character, given on a grid of 10 × 14 units.
struct Cell {
    x: f32,
    y: f32,
    width: f32,
    height: f32,
}

impl Cell {
    fn glyph(&self, character: char) -> Option<Path> {
        let mut path = PathBuilder::new();
        let p = |x: f32, y: f32| (self.x + x * self.width / 10.0, self.y + y * self.height / 14.0);
        let mut line = |points: &[(f32, f32)]| {
            for (i, point) in points.iter().enumerate() {
                let (x, y) = p(point.0, point.1);
                if i == 0 { path.move_to(x, y) } else { path.line_to(x, y) }
            }
        };
        // Start point, then control, control and end point of each curve.
        let curves: &[&[(f32, f32)]] = match character {
            '0' => &[&[(5.0, 0.0), (11.7, 0.0), (11.7, 14.0), (5.0, 14.0), (-1.7, 14.0), (-1.7, 0.0), (5.0, 0.0)]],
            '1' => {
                line(&[(2.6, 3.0), (6.2, 0.0), (6.2, 14.0)]);
                &[]
            }
            '2' => {
                line(&[(9.6, 14.0), (0.4, 14.0)]);
                &[&[(0.4, 3.6), (1.2, -1.3), (9.4, -1.3), (9.4, 3.9), (9.4, 7.4), (4.0, 10.0), (0.4, 14.0)]]
            }
            '3' => &[&[
                (0.6, 1.4),
                (3.4, -0.9),
                (9.2, -0.4),
                (9.2, 3.5),
                (9.2, 6.4),
                (6.4, 6.7),
                (4.2, 6.7),
                (7.0, 6.7),
                (9.8, 7.4),
                (9.8, 10.3),
                (9.8, 14.9),
                (3.0, 15.0),
                (0.2, 12.4),
            ]],
            '4' => {
                line(&[(7.4, 14.0), (7.4, 0.0), (0.0, 9.8), (10.0, 9.8)]);
                &[]
            }
            '5' => {
                line(&[(9.0, 0.0), (1.6, 0.0), (1.0, 6.2)]);
                &[&[(1.0, 6.2), (4.0, 4.6), (9.8, 4.9), (9.8, 9.5), (9.8, 14.9), (3.0, 15.0), (0.2, 12.5)]]
            }
            '6' => &[&[
                (8.8, 0.8),
                (4.2, -1.2),
                (0.1, 2.6),
                (0.1, 8.8),
                (0.1, 15.7),
                (9.9, 15.7),
                (9.9, 9.6),
                (9.9, 4.2),
                (1.6, 4.2),
                (0.2, 9.0),
            ]],
            '7' => {
                line(&[(0.2, 0.0), (9.8, 0.0), (3.8, 14.0)]);
                &[]
            }
            '8' => &[
                &[(5.0, 0.0), (10.4, 0.0), (10.4, 6.7), (5.0, 6.7), (-0.4, 6.7), (-0.4, 0.0), (5.0, 0.0)],
                &[(5.0, 6.7), (11.6, 6.7), (11.6, 14.0), (5.0, 14.0), (-1.6, 14.0), (-1.6, 6.7), (5.0, 6.7)],
            ],
            '9' => &[&[
                (1.2, 13.2),
                (5.8, 15.2),
                (9.9, 11.4),
                (9.9, 5.2),
                (9.9, -1.7),
                (0.1, -1.7),
                (0.1, 4.4),
                (0.1, 9.8),
                (8.4, 9.8),
                (9.8, 5.0),
            ]],
            '+' => {
                line(&[(0.4, 7.0), (9.6, 7.0)]);
                line(&[(5.0, 2.6), (5.0, 11.4)]);
                &[]
            }
            _ => return None,
        };
        for curve in curves {
            let (x, y) = p(curve[0].0, curve[0].1);
            path.move_to(x, y);
            for segment in curve[1..].as_chunks::<3>().0 {
                let [(x1, y1), (x2, y2), (x3, y3)] = segment.map(|(x, y)| p(x, y));
                path.cubic_to(x1, y1, x2, y2, x3, y3);
            }
        }
        path.finish()
    }
}

fn color((r, g, b): Rgb) -> Color {
    Color::from_rgba8(r, g, b, 0xFF)
}

// The shapes below have fixed, valid dimensions, so the builders cannot fail; an empty path would draw nothing.
fn finish(path: PathBuilder) -> Path {
    path.finish().unwrap_or_else(|| PathBuilder::from_rect(Rect::from_xywh(0.0, 0.0, 0.01, 0.01).expect("valid rectangle")))
}

fn circle(x: f32, y: f32, radius: f32) -> Path {
    let mut path = PathBuilder::new();
    path.push_circle(x, y, radius);
    finish(path)
}

fn polyline(points: &[(f32, f32)]) -> Path {
    let mut path = PathBuilder::new();
    for (i, (x, y)) in points.iter().enumerate() {
        if i == 0 { path.move_to(*x, *y) } else { path.line_to(*x, *y) }
    }
    finish(path)
}

fn rounded_rect(x: f32, y: f32, width: f32, height: f32, radius: f32) -> Path {
    const CURVE: f32 = 0.552_284_8; // control point distance of a quarter circle
    let (right, bottom, k) = (x + width, y + height, radius * (1.0 - CURVE));
    let mut path = PathBuilder::new();
    path.move_to(x + radius, y);
    path.line_to(right - radius, y);
    path.cubic_to(right - k, y, right, y + k, right, y + radius);
    path.line_to(right, bottom - radius);
    path.cubic_to(right, bottom - k, right - k, bottom, right - radius, bottom);
    path.line_to(x + radius, bottom);
    path.cubic_to(x + k, bottom, x, bottom - k, x, bottom - radius);
    path.line_to(x, y + radius);
    path.cubic_to(x, y + k, x + k, y, x + radius, y);
    path.close();
    finish(path)
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::path::PathBuf;

    const PNG_SIGNATURE: [u8; 8] = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    const NORMAL: IconVariant = IconVariant { paused: false, unread: false, badge: TrayBadge::NONE };

    fn badge(count: usize, kind: TrayBadgeKind) -> IconVariant {
        IconVariant { badge: TrayBadge::new(count, kind), ..NORMAL }
    }

    fn parse_ico(ico: &[u8]) -> Vec<(u32, usize, usize)> {
        let u16_at = |at: usize| u16::from_le_bytes(ico[at..at + 2].try_into().unwrap());
        let u32_at = |at: usize| u32::from_le_bytes(ico[at..at + 4].try_into().unwrap()) as usize;
        let side = |b: u8| if b == 0 { 256 } else { u32::from(b) };
        assert_eq!((0, 1), (u16_at(0), u16_at(2)));
        (0..usize::from(u16_at(4)))
            .map(|i| {
                let entry = 6 + 16 * i;
                assert_eq!(side(ico[entry]), side(ico[entry + 1]));
                assert_eq!(32, u16_at(entry + 6));
                (side(ico[entry]), u32_at(entry + 8), u32_at(entry + 12))
            })
            .collect()
    }

    #[test]
    fn ico_contains_one_png_image_per_size() {
        let ico = create_ico(&ICO_SIZES, NORMAL).unwrap();
        let entries = parse_ico(&ico);
        assert_eq!(ICO_SIZES.to_vec(), entries.iter().map(|e| e.0).collect::<Vec<_>>());
        for (_, _, offset) in &entries {
            assert_eq!(PNG_SIGNATURE, ico[*offset..offset + 8]);
        }
        let last = entries.last().unwrap();
        assert_eq!(ico.len(), last.1 + last.2);
    }

    #[test]
    fn rendered_icon_has_transparent_corners_and_an_opaque_tile() {
        let pixels = render_rgba(32, NORMAL).unwrap();
        let alpha = |x: usize, y: usize| pixels[(y * 32 + x) * 4 + 3];
        assert_eq!(0, alpha(0, 0));
        assert_eq!(255, alpha(16, 16));
        assert_eq!(255, alpha(4, 28));
    }

    #[test]
    fn paused_and_unread_variants_differ_from_the_normal_icon() {
        let normal = render_rgba(32, NORMAL).unwrap();
        let paused = render_rgba(32, IconVariant { paused: true, ..NORMAL }).unwrap();
        let unread = render_rgba(32, IconVariant { unread: true, ..NORMAL }).unwrap();
        assert_ne!(normal, paused);
        assert_ne!(normal, unread);
        assert_ne!(paused, unread);
    }

    #[test]
    fn tray_icon_with_a_count_badge_renders_at_every_tray_size() {
        for (count, paused) in [(0, false), (7, false), (150, false), (7, true), (150, true)] {
            for kind in [TrayBadgeKind::New, TrayBadgeKind::Unread] {
                for size in TRAY_SIZES {
                    let variant = IconVariant { paused, ..badge(count, kind) };
                    assert_eq!((size * size * 4) as usize, render_rgba(size, variant).unwrap().len());
                    assert!(!render_png(size, variant).unwrap().is_empty());
                }
            }
        }
    }

    #[test]
    fn count_badges_differ_by_number_and_kind_and_an_empty_badge_draws_nothing() {
        let render = |variant| render_rgba(32, variant).unwrap();
        let plain = render(NORMAL);
        let seven = render(badge(7, TrayBadgeKind::New));
        assert_eq!(plain, render(badge(0, TrayBadgeKind::New)));
        assert_ne!(plain, seven);
        assert_ne!(seven, render(badge(8, TrayBadgeKind::New)));
        assert_ne!(seven, render(badge(7, TrayBadgeKind::Unread)));
        assert_ne!(seven, render(badge(150, TrayBadgeKind::New)));
    }

    #[test]
    fn every_number_looks_different_even_on_the_smallest_icon() {
        let images: std::collections::HashSet<_> =
            (1..=10).map(|n| render_rgba(16, badge(n, TrayBadgeKind::New)).unwrap()).collect();
        assert_eq!(10, images.len());
        let images: std::collections::HashSet<_> =
            (1..=100).map(|n| render_rgba(24, badge(n, TrayBadgeKind::New)).unwrap()).collect();
        assert_eq!(100, images.len());
    }

    #[test]
    fn new_mail_is_red_and_unread_mail_is_orange() {
        // Just inside the top edge of the pill, beside the digits.
        for (kind, expected) in [(TrayBadgeKind::New, NEW_BADGE), (TrayBadgeKind::Unread, UNREAD_BADGE)] {
            let pixels = render_rgba(64, badge(7, kind)).unwrap();
            let at = (4 * 64 + 44) * 4;
            assert_eq!([expected.0, expected.1, expected.2, 255], pixels[at..at + 4]);
        }
    }

    #[test]
    fn invalid_sizes_are_rejected() {
        assert_eq!(Err(IconError::SizeCount), create_ico(&[], NORMAL));
        assert_eq!(Err(IconError::Size), render_rgba(0, NORMAL));
        assert_eq!(Err(IconError::Size), render_rgba(257, NORMAL));
    }

    #[test]
    fn committed_executable_icon_has_every_size() {
        let path = PathBuf::from(env!("CARGO_MANIFEST_DIR")).join("../../../src/MailMonitor.Desktop/Assets/MailMonitor.ico");
        let entries = parse_ico(&std::fs::read(path).unwrap());
        assert_eq!(ICO_SIZES.to_vec(), entries.iter().map(|e| e.0).collect::<Vec<_>>());
    }

    /// Writes tray icon variants to `MAILMONITOR_SCREENSHOT_DIR` for visual review.
    #[test]
    #[ignore = "writes preview images; set MAILMONITOR_SCREENSHOT_DIR"]
    fn tray_icon_previews() {
        let directory = PathBuf::from(std::env::var_os("MAILMONITOR_SCREENSHOT_DIR").expect("MAILMONITOR_SCREENSHOT_DIR"));
        std::fs::create_dir_all(&directory).unwrap();
        let paused = |variant| IconVariant { paused: true, ..variant };
        for (name, variant) in [
            ("none", NORMAL),
            ("new-3", badge(3, TrayBadgeKind::New)),
            ("new-42", badge(42, TrayBadgeKind::New)),
            ("new-150", badge(150, TrayBadgeKind::New)),
            ("unread-7", badge(7, TrayBadgeKind::Unread)),
            ("unread-150-paused", paused(badge(150, TrayBadgeKind::Unread))),
            ("paused", paused(NORMAL)),
        ] {
            for size in [16, 24, 32, 64] {
                std::fs::write(directory.join(format!("tray-{name}-{size}.png")), render_png(size, variant).unwrap()).unwrap();
            }
        }
        // All digits in one strip: 10 numbers side by side, 128 pixels each.
        let mut strip = Pixmap::new(1280, 128).unwrap();
        for (i, n) in [1, 2, 3, 4, 5, 6, 78, 90, 8, 9].into_iter().enumerate() {
            let icon = render(128, badge(n, TrayBadgeKind::New)).unwrap();
            strip.draw_pixmap(i as i32 * 128, 0, icon.as_ref(), &Default::default(), Transform::identity(), None);
        }
        std::fs::write(directory.join("digits.png"), strip.encode_png().unwrap()).unwrap();
    }
}
