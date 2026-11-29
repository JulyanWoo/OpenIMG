use eframe::egui::{self, Color32};
use serde::{Deserialize, Serialize};

#[derive(Clone, Copy, Default, PartialEq, Eq, Deserialize, Serialize)]
#[serde(rename_all = "snake_case")]
pub(super) enum Theme {
    #[default]
    Emerald,
    Amethyst,
    Ocean,
    Ruby,
    Amber,
    Slate,
    Light,
}

#[derive(Clone, Copy)]
pub(super) struct Palette {
    pub(super) background: Color32,
    pub(super) surface: Color32,
    pub(super) rail: Color32,
    pub(super) accent: Color32,
    pub(super) selection: Color32,
    pub(super) on_selection: Color32,
    pub(super) error: Color32,
}

impl Theme {
    pub(super) const OPTIONS: &[Self] = &[
        Self::Emerald,
        Self::Amethyst,
        Self::Ocean,
        Self::Ruby,
        Self::Amber,
        Self::Slate,
        Self::Light,
    ];

    pub(super) fn label(self) -> &'static str {
        match self {
            Self::Emerald => "Esmeralda",
            Self::Amethyst => "Amatista",
            Self::Ocean => "Océano",
            Self::Ruby => "Rubí",
            Self::Amber => "Ámbar",
            Self::Slate => "Pizarra",
            Self::Light => "Claro",
        }
    }

    pub(super) fn palette(self) -> Palette {
        let (background, surface, rail, accent, selection) = match self {
            Self::Emerald => (0x111115, 0x18181d, 0x14181e, 0x95e3c9, 0x264741),
            Self::Amethyst => (0x15121c, 0x211a2b, 0x1b1524, 0xd5bafd, 0x493364),
            Self::Ocean => (0x0e1721, 0x172331, 0x101d2a, 0x94caff, 0x264869),
            Self::Ruby => (0x1a1217, 0x261920, 0x21141b, 0xffaeb7, 0x5c2c3c),
            Self::Amber => (0x181510, 0x252018, 0x201a12, 0xffd196, 0x584020),
            Self::Slate => (0x10151a, 0x1a2129, 0x141b23, 0xc0cedd, 0x364556),
            Self::Light => (0xf4f6fa, 0xffffff, 0xe9eef5, 0x294a83, 0xd9e5ff),
        };
        let color = |hex: u32| Color32::from_rgb((hex >> 16) as u8, (hex >> 8) as u8, hex as u8);
        let light = self == Self::Light;
        Palette {
            background: color(background),
            surface: color(surface),
            rail: color(rail),
            accent: color(accent),
            selection: color(selection),
            on_selection: color(if light { 0x172949 } else { 0xf7f7fc }),
            error: color(if light { 0x9c2638 } else { 0xffa7ae }),
        }
    }

    pub(super) fn apply(self, ctx: &egui::Context) {
        let light = self == Self::Light;
        let mode = if light {
            egui::Theme::Light
        } else {
            egui::Theme::Dark
        };
        let colors = self.palette();
        let mut visuals = if light {
            egui::Visuals::light()
        } else {
            egui::Visuals::dark()
        };
        visuals.panel_fill = colors.surface;
        visuals.window_fill = colors.surface;
        visuals.extreme_bg_color = colors.background;
        visuals.hyperlink_color = colors.accent;
        visuals.selection.bg_fill = colors.selection;
        visuals.selection.stroke = egui::Stroke::new(1.0, colors.on_selection);
        visuals.error_fg_color = colors.error;
        ctx.set_visuals_of(mode, visuals);
        ctx.set_theme(mode);
    }
}
