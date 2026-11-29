use std::{fs, path::PathBuf, sync::Arc};

use eframe::egui::{self, Color32, FontFamily, FontId, RichText, text::LayoutJob};

#[derive(Clone, Copy, PartialEq, Eq)]
pub(super) enum Page {
    Restore,
    History,
    Settings,
}

const MODULES: &[(&str, char, Option<Page>)] = &[
    ("Restaurar", '\u{e91b}', Some(Page::Restore)),
    ("Metadata Cleaner", '\u{e74d}', None),
    ("Furniture Sorter", '\u{e8b7}', None),
];

pub(super) fn install_icons(ctx: &egui::Context) -> bool {
    let Some(windows) = std::env::var_os("SystemRoot") else {
        return false;
    };
    let path = PathBuf::from(windows).join("Fonts/segmdl2.ttf");
    let Ok(bytes) = fs::read(path) else {
        return false;
    };
    let mut fonts = egui::FontDefinitions::default();
    fonts.font_data.insert(
        "windows-icons".into(),
        Arc::new(egui::FontData::from_owned(bytes)),
    );
    fonts.families.insert(
        FontFamily::Name("windows-icons".into()),
        vec!["windows-icons".into()],
    );
    ctx.set_fonts(fonts);
    true
}

pub(super) fn show(
    ui: &mut egui::Ui,
    current: &mut Page,
    expanded: &mut bool,
    icons: bool,
    colors: super::theme::Palette,
) {
    let accent = colors.accent;
    let wide = *expanded || !icons;
    let width = if wide { 205.0 } else { 60.0 };
    egui::Panel::left("navigation")
        .exact_size(width)
        .resizable(false)
        .frame(egui::Frame::new().fill(colors.rail).inner_margin(8))
        .show(ui, |ui| {
            ui.add_space(3.0);
            if icons {
                let toggle = if wide {
                    "Contraer barra"
                } else {
                    "Expandir barra"
                };
                if entry(ui, toggle, '\u{e700}', false, true, false, accent).clicked() {
                    *expanded = !*expanded;
                }
            }
            if wide {
                ui.label(RichText::new("OpenIMG").size(20.0).strong().color(accent));
            }
            ui.add_space(13.0);
            for &(label, icon, page) in MODULES {
                let response = ui
                    .add_enabled_ui(page.is_some(), |ui| {
                        entry(ui, label, icon, wide, icons, page == Some(*current), accent)
                    })
                    .inner;
                if let Some(page) = page {
                    if response.clicked() {
                        *current = page;
                    }
                } else {
                    response.on_disabled_hover_text(format!("{label} · Integración pendiente"));
                }
            }
            ui.with_layout(egui::Layout::bottom_up(egui::Align::Min), |ui| {
                ui.add_space(3.0);
                for (label, icon, page) in [
                    ("Ajustes", '\u{e713}', Page::Settings),
                    ("Historial", '\u{e81c}', Page::History),
                ] {
                    if entry(ui, label, icon, wide, icons, page == *current, accent).clicked() {
                        *current = page;
                    }
                }
                ui.add_space(8.0);
                ui.separator();
            });
        });
}

fn entry(
    ui: &mut egui::Ui,
    label: &str,
    icon: char,
    wide: bool,
    icons: bool,
    selected: bool,
    accent: Color32,
) -> egui::Response {
    let mut text = LayoutJob::default();
    if icons {
        text.append(
            &icon.to_string(),
            0.0,
            egui::TextFormat {
                font_id: FontId::new(17.0, FontFamily::Name("windows-icons".into())),
                color: if selected {
                    accent
                } else {
                    ui.visuals().text_color()
                },
                ..Default::default()
            },
        );
    }
    if wide || !icons {
        text.append(
            label,
            if icons { 11.0 } else { 0.0 },
            egui::TextFormat {
                font_id: FontId::proportional(14.0),
                color: ui.visuals().text_color(),
                ..Default::default()
            },
        );
    }
    let width = if wide { ui.available_width() } else { 44.0 };
    let response = ui.add_sized(
        [width, 42.0],
        egui::Button::selectable(selected, text).corner_radius(7),
    );
    response.widget_info(|| {
        egui::WidgetInfo::selected(egui::Role::Button, response.enabled(), selected, label)
    });
    response.on_hover_text(label)
}
