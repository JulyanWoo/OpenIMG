use std::{path::PathBuf, sync::mpsc, thread, time::Duration};

use eframe::egui;

use crate::queue::Job;

type ImageKey = (PathBuf, String);

pub(super) struct Comparison {
    original: Preview,
    candidate: Preview,
    selected: Option<i64>,
    split: f32,
}

#[derive(Default)]
struct Preview {
    key: Option<ImageKey>,
    image: Option<Result<egui::TextureHandle, String>>,
    pending: Option<mpsc::Receiver<Result<egui::ColorImage, String>>>,
}

impl Default for Comparison {
    fn default() -> Self {
        Self {
            original: Preview::default(),
            candidate: Preview::default(),
            selected: None,
            split: 0.5,
        }
    }
}

impl Comparison {
    pub(super) fn show(
        &mut self,
        ui: &mut egui::Ui,
        job: Option<&Job>,
        colors: super::theme::Palette,
    ) {
        self.original.load(
            job.map(|job| (job.original.as_str(), job.source_sha256.as_str())),
            ui.ctx(),
        );
        self.candidate.load(
            job.and_then(|job| {
                job.candidate
                    .as_deref()
                    .zip(job.candidate_sha256.as_deref())
                    .or_else(|| {
                        job.captured_path
                            .as_deref()
                            .zip(job.captured_sha256.as_deref())
                    })
            }),
            ui.ctx(),
        );
        let selection = job.map(|job| job.id);
        if self.selected != selection {
            self.selected = selection;
            self.split = 0.5;
        }
        let original = self.original.texture();
        let candidate = self.candidate.texture();
        ui.horizontal(|ui| {
            ui.strong("Antes · Original");
            ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                ui.strong("Después · GPT");
            });
        });
        let height = (ui.ctx().content_rect().height() * 0.56).clamp(240.0, 660.0);
        let compare = original.is_some() && candidate.is_some();
        let sense = if compare {
            egui::Sense::click_and_drag()
        } else {
            egui::Sense::hover()
        };
        let (canvas, response) =
            ui.allocate_exact_size(egui::vec2(ui.available_width(), height), sense);
        let painter = ui.painter_at(canvas);
        let fill = colors.surface;
        painter.rect_filled(canvas, 8, fill);
        let inset = canvas.shrink(6.0);
        match (original, candidate) {
            (Some(original), Some(candidate)) => {
                let area = fit(inset, original.size_vec2());
                if (response.clicked() || response.dragged() || response.drag_started())
                    && let Some(pointer) = response.interact_pointer_pos()
                {
                    response.request_focus();
                    self.split = ((pointer.x - area.left()) / area.width()).clamp(0.0, 1.0);
                }
                if response.has_focus() {
                    ui.input_mut(|input| {
                        for (key, delta) in [
                            (egui::Key::ArrowLeft, -0.025),
                            (egui::Key::ArrowRight, 0.025),
                        ] {
                            if input.consume_key(egui::Modifiers::NONE, key) {
                                self.split = (self.split + delta).clamp(0.0, 1.0);
                            }
                        }
                        if input.consume_key(egui::Modifiers::NONE, egui::Key::Home) {
                            self.split = 0.0;
                        }
                        if input.consume_key(egui::Modifiers::NONE, egui::Key::End) {
                            self.split = 1.0;
                        }
                    });
                }
                let x = egui::lerp(area.x_range(), self.split);
                let before = egui::Rect::from_min_max(area.min, egui::pos2(x, area.bottom()));
                let after = egui::Rect::from_min_max(egui::pos2(x, area.top()), area.max);
                paint_image(&painter.with_clip_rect(before), original, area);
                paint_image(
                    &painter.with_clip_rect(after),
                    candidate,
                    fit(area, candidate.size_vec2()),
                );
                let color = colors.accent;
                let handle = egui::pos2(x, area.center().y);
                painter.line_segment(
                    [egui::pos2(x, area.top()), egui::pos2(x, area.bottom())],
                    egui::Stroke::new(2.0, color),
                );
                painter.circle(
                    handle,
                    15.0,
                    fill,
                    egui::Stroke::new(if response.has_focus() { 3.0 } else { 1.5 }, color),
                );
                for direction in [-1.0, 1.0] {
                    let tip = handle + egui::vec2(direction * 8.0, 0.0);
                    let base = handle + egui::vec2(direction * 4.0, 0.0);
                    painter.line_segment(
                        [tip, base + egui::vec2(0.0, -4.0)],
                        egui::Stroke::new(1.5, color),
                    );
                    painter.line_segment(
                        [tip, base + egui::vec2(0.0, 4.0)],
                        egui::Stroke::new(1.5, color),
                    );
                }
                response.widget_info(|| {
                    egui::WidgetInfo::slider(
                        true,
                        f64::from(self.split * 100.0),
                        "Divisor antes y después",
                    )
                });
                response
                    .on_hover_cursor(egui::CursorIcon::ResizeHorizontal)
                    .on_hover_text("Arrastra la línea o usa las flechas izquierda y derecha");
            }
            (Some(texture), None) | (None, Some(texture)) => {
                paint_image(&painter, texture, fit(inset, texture.size_vec2()));
            }
            (None, None) => {
                painter.text(
                    canvas.center(),
                    egui::Align2::CENTER_CENTER,
                    if self.original.pending.is_some() {
                        "Cargando imagen…"
                    } else {
                        "Selecciona una foto"
                    },
                    egui::FontId::proportional(14.0),
                    ui.visuals().weak_text_color(),
                );
            }
        }
        if let Some(Err(error)) = &self.original.image {
            ui.label(format!("Original · {error}"));
        }
        if let Some(Err(error)) = &self.candidate.image {
            ui.label(format!("Resultado · {error}"));
        } else if original.is_some() && candidate.is_none() {
            ui.weak(if self.candidate.pending.is_some() {
                "Cargando resultado…"
            } else {
                "Esperando el resultado de GPT"
            });
        }
    }
}

fn fit(bounds: egui::Rect, size: egui::Vec2) -> egui::Rect {
    let scale = (bounds.width() / size.x)
        .min(bounds.height() / size.y)
        .max(0.0);
    egui::Rect::from_center_size(bounds.center(), size * scale)
}

fn paint_image(painter: &egui::Painter, texture: &egui::TextureHandle, area: egui::Rect) {
    painter.image(
        texture.id(),
        area,
        egui::Rect::from_min_max(egui::Pos2::ZERO, egui::pos2(1.0, 1.0)),
        egui::Color32::WHITE,
    );
}

impl Preview {
    fn load(&mut self, selection: Option<(&str, &str)>, ctx: &egui::Context) {
        let key = selection.map(|(path, hash)| (PathBuf::from(path), hash.to_owned()));
        if self.key != key && self.pending.is_none() {
            self.key = key.clone();
            self.image = None;
            self.pending = key.clone().map(|(path, hash)| {
                let (send, receive) = mpsc::channel();
                let ctx = ctx.clone();
                thread::spawn(move || {
                    let image = crate::review::thumbnail(&path, &hash)
                        .map(|image| {
                            let rgba = image.into_rgba8();
                            egui::ColorImage::from_rgba_unmultiplied(
                                [rgba.width() as usize, rgba.height() as usize],
                                rgba.as_raw(),
                            )
                        })
                        .map_err(|error| error.to_string());
                    let _ = send.send(image);
                    ctx.request_repaint();
                });
                receive
            });
        }
        if let Some(pending) = &self.pending {
            match pending.try_recv() {
                Ok(result) => {
                    if self.key == key {
                        self.image = Some(result.map(|image| {
                            ctx.load_texture("restoration-preview", image, Default::default())
                        }));
                    } else {
                        self.image = None;
                        ctx.request_repaint();
                    }
                    self.pending = None;
                }
                Err(mpsc::TryRecvError::Disconnected) => {
                    self.pending = None;
                    self.image = Some(Err("No se pudo cargar la imagen.".into()));
                }
                Err(mpsc::TryRecvError::Empty) => {
                    ctx.request_repaint_after(Duration::from_millis(150))
                }
            }
        }
    }

    fn texture(&self) -> Option<&egui::TextureHandle> {
        self.image.as_ref().and_then(|image| image.as_ref().ok())
    }
}
