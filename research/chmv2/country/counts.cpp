#include <algorithm>
#include <cstddef>
#include <cstdint>
#include <vector>

// Source rows and output centres are ordered north to south. Moving window
// sums let overlapping 20 m windows share work without resampling any pixels.
extern "C" void windows(const uint8_t* image, const uint8_t* valid,
                        int height, int width, const int* centreY, const int* sides,
                        int rowCount, const int* centreX, int columnCount, uint16_t* result) {
    std::vector<int> crownColumns(width), validColumns(width);
    auto accumulateRow = [&](int y, int sign) {
        const auto offset = static_cast<std::size_t>(y) * width;
        const uint8_t* row = image + offset;
        if (valid == nullptr) {
            for (int x = 0; x < width; ++x)
                crownColumns[x] += sign * (row[x] >= 2);
        } else {
            const uint8_t* mask = valid + offset;
            for (int x = 0; x < width; ++x) {
                validColumns[x] += sign * (mask[x] != 0);
                crownColumns[x] += sign * (mask[x] != 0 && row[x] >= 2);
            }
        }
    };

    int top = 0, bottom = 0;
    for (int y = 0; y < rowCount; ++y) {
        const int north = centreY[y] - sides[y] / 2;
        const int first = std::clamp(north, 0, height);
        const int last = std::clamp(north + sides[y], 0, height);
        while (bottom < last) accumulateRow(bottom++, 1);
        while (top < first) accumulateRow(top++, -1);

        int left = 0, right = 0, crowns = 0, measured = 0;
        for (int x = 0; x < columnCount; ++x) {
            const int west = centreX[x] - sides[y] / 2;
            const int start = std::clamp(west, 0, width);
            const int stop = std::clamp(west + sides[y], 0, width);
            while (right < stop) {
                crowns += crownColumns[right];
                measured += validColumns[right++];
            }
            while (left < start) {
                crowns -= crownColumns[left];
                measured -= validColumns[left++];
            }
            const auto cell = (static_cast<std::size_t>(y) * columnCount + x) * 2;
            result[cell] = static_cast<uint16_t>(crowns);
            result[cell + 1] = static_cast<uint16_t>(valid ? measured : (stop - start) * (last - first));
        }
    }
}
