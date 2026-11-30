/*
 * Owns the screen and shows a full-screen image stored in the data flash, with the current preset number.
 *   opentone set asset 120 assets/hello-red.rle -d mustang-lt25     (once; survives firmware updates)
 *   opentone patch stock.bin out.bin --hook tick=hooks/opentone.c
 *
 * The image lives in data-flash slots (about 1.1 MB available) instead of the firmware, so it can be
 * changed without reflashing. Either an OpenTone .rle (hooks/tools/bmp2rle.py) or a 24-bit BMP works.
 * Nothing is drawn if the slot holds no valid asset. ot_lcd_take() keeps the firmware's repaints off
 * screen, and ot_ui_keepalive() redraws over them.
 */
#include "opentone.h"

#ifndef BOOT_IMAGE_DELAY_MS
#define BOOT_IMAGE_DELAY_MS 500
#endif
#ifndef BOOT_IMAGE_SLOT
#define BOOT_IMAGE_SLOT 120
#endif

const char* uint32_to_str(uint32_t value) {
    static char buffer[12];

    int i = 10;
    buffer[i] = '\0';

    do {
        buffer[--i] = '0' + (value % 10);
        value /= 10;
    } while (value > 0);

    return &buffer[i];
}

/* Loaded from the data flash once and kept: reading it takes several slot reads, too slow per repaint. */
static uint8_t *image;
static size_t image_len;
static bool image_tried;

static void draw(ot_manager *mgr) {
    if (!image_tried) {
        image_tried = true;
        image = ot_asset_load(mgr, BOOT_IMAGE_SLOT, &image_len);
    }

    if (!image) return;
    if (!ot_lcd_rle(image, image_len, 0, 0)) {
        ot_lcd_bmp(image, image_len, 0, 0);
    }

    uint32_t preset = ot_current_preset(mgr);
    const char* presetString = uint32_to_str(preset);

    ot_lcd_text(10, OT_LCD_HEIGHT - 25, presetString, fw_strlen(presetString), OT_YELLOW, OT_FONT_SMALL);
}

static bool take_tried;

OT_TICK(mgr) {
    /* Show our own buffer so firmware repaints stay hidden; without the memory, fall back to redrawing
     * over them. Tried once, so a failed allocation is not retried every millisecond. */
    if (!take_tried) { take_tried = true; ot_lcd_take(); }
    ot_ui_keepalive(mgr, draw);
}