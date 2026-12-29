import { Pipe, PipeTransform } from '@angular/core';
import { shortId } from '../utils/short-id.util';

@Pipe({ name: 'shortId', standalone: true })
export class ShortIdPipe implements PipeTransform {
  transform(id: string | null | undefined): string {
    return shortId(id);
  }
}
