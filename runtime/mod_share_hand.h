/* The outline of a player's hand on the fighter select screen: what mod_share_draw.h leaves out so the hand stays on top. */
#pragma once
/* Horizontal bounds per strip in the game's 1920 x 1080 coordinates, relative
 * to the stick cursor. Include the player number and a margin for animation. */
enum { SHARE_HAND_ROW = 8, SHARE_HAND_ROWS = 20 };
typedef struct ShareHandShape { short top, rows, left, right, span[SHARE_HAND_ROWS][2]; } ShareHandShape;
static const ShareHandShape share_hand_shapes[] = {
    /* Pointing at the grid with a player token. */
    {-40, 17, -41, 90, {
        {-25, 25}, {-33, 33}, {-38, 38}, {-41, 41}, {-41, 41}, {-41, 41},
        {-41, 46}, {-38, 62}, {-33, 82}, {-26, 86}, {5, 89}, {9, 90},
        {15, 90}, {23, 90}, {32, 86}, {39, 79}, {46, 70}
    }},
    /* Open glove above the player panels. */
    {-16, 19, -50, 82, {
        {-10, 23}, {-24, 45}, {-30, 53}, {-30, 64}, {-28, 66}, {-25, 66},
        {-22, 65}, {-17, 64}, {-11, 64}, {-9, 66}, {-40, 70}, {-49, 75},
        {-50, 81}, {-46, 82}, {-22, 82}, {-7, 77}, {17, 67}, {26, 58}, {33, 48}
    }}
};
