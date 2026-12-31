#pragma once
/* (hle_rb_movie.c) What the rule for Final Smash movies knows, kept with every state (hle_rb_state.c) and put back whole by a load.
 * Values that belong together go in here, never beside it. */
typedef struct RbMovie {
    long long prep_at, start_at;   /* the logic frames of the last prepare_movie and start_movie, -1: none */
    int start_2d;                  /* that movie was started by start_movie_on_rendering_2d (Steve's) */
} RbMovie;
void rb_movie_save(RbMovie *to);
void rb_movie_load(const RbMovie *from);
