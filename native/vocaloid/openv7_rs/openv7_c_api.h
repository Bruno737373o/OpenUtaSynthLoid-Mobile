#pragma once

#include <stddef.h>

#ifdef __cplusplus
extern "C" {
#endif

typedef struct Ov7Handle Ov7Handle;

Ov7Handle* ov7_voice_open(const char* bank_dir, char* err_buf, size_t err_cap);
void ov7_voice_close(Ov7Handle* handle);
char* ov7_voice_speakers_json(Ov7Handle* handle);
float* ov7_voice_render(Ov7Handle* handle, const char* score_json, size_t total_samples,
                        size_t* out_len, char* err_buf, size_t err_cap);
void ov7_free_samples(float* ptr, size_t len);
void ov7_free_string(char* ptr);

#ifdef __cplusplus
}
#endif
